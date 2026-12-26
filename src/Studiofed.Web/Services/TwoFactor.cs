using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>An account's second factors, as its settings page shows them.</summary>
public sealed record TwoFactorStatus(bool Enabled, bool TotpEnabled, int RecoveryCodesLeft, IReadOnlyList<Passkey> Passkeys, bool Required);

/// <summary>What the browser needs to answer a challenge: its token, and WebAuthn options when a passkey can answer.</summary>
public sealed record ChallengeStart(string Challenge, IReadOnlyList<string> Methods, JsonElement? PasskeyOptions);

/// <summary>
/// A signed-in account's answer to a step-up challenge (<see cref="TwoFactor.BeginStepUpAsync"/>): a code from the
/// authenticator app, a recovery code, or a passkey's answer.
/// </summary>
public sealed record StepUp(string? Challenge, string? Code, JsonElement? Credential);

/// <summary>
/// Two-factor sign-in: an authenticator app (TOTP), passkeys, and one-time recovery codes. With either an app or a
/// passkey set up, a password alone no longer signs in: <see cref="BeginSecondFactorAsync"/> opens a challenge, which
/// a code or a passkey answers. A passkey can also sign in on its own (it's already two factors: the device and its
/// PIN or biometric). Admins must have two-factor sign-in, and until they do their sessions can only set it up.
/// Changing what signs in (turning a factor off, new recovery codes, adding a passkey) needs the password and, with
/// two-factor on, a second factor again, so a stolen session alone can't take the account over. Wrong passwords
/// (<see cref="PasswordChecks"/>) and answers are counted, so neither can be guessed at length. Signing in and every change
/// hold the account's lock and check that the password they were started with is still the password.
/// </summary>
public sealed class TwoFactor(
    AppDbContext db,
    PublicUrls urls,
    IOptions<AuthOptions> authOptions,
    Func<Fido2Configuration, IFido2>? fido2Factory = null)
{
    public const string TotpMethod = "totp";
    public const string RecoveryCodeMethod = "recovery_code";
    public const string PasskeyMethod = "passkey";

    private const int RecoveryCodeCount = 10;
    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Wrong second-factor answers an account takes in <see cref="FailureWindow"/>, whatever the challenge.</summary>
    public const int MaxFailuresPerWindow = 10;
    /// <summary>How long after starting to set up an authenticator app a code from it can turn it on.</summary>
    public static readonly TimeSpan TotpSetUpLasts = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    public async Task<TwoFactorStatus> StatusAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.AsNoTracking().FirstAsync(x => x.Id == userId, cancellationToken);
        var passkeys = await db.Passkeys.AsNoTracking().Where(x => x.LocalUserId == userId).OrderBy(x => x.CreatedUtc).ToListAsync(cancellationToken);
        var codes = await db.RecoveryCodes.CountAsync(x => x.LocalUserId == userId && x.UsedUtc == null, cancellationToken);
        return new(user.TwoFactorEnabled, user.TotpEnabledUtc is not null, codes, passkeys, user.Role != UserRole.User && !user.TwoFactorEnabled);
    }

    // ---- the authenticator app ----

    /// <summary>
    /// Starts setting up an authenticator app, after checking the password and (with two-factor on) a second factor: a
    /// new secret, and its otpauth:// URI for a QR code, or the error. Without that check, a stolen session could turn
    /// two-factor on and lock its owner out. Nothing changes for signing in until <see cref="ConfirmTotpAsync"/> gets a
    /// code from it.
    /// </summary>
    public async Task<(string? Secret, string? Uri, string? Error)> BeginTotpAsync(HttpRequest request, Guid userId, string? password, StepUp? stepUp, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        if (user.TotpEnabledUtc is not null)
        {
            return (null, null, AlreadySetUp);
        }

        var secret = Totp.NewSecret();
        var error = await ChangeAsync(request, user, password, stepUp, async () =>
        {
            if (user.TotpEnabledUtc is not null)
            {
                return AlreadySetUp;
            }

            user.TotpSecret = secret;
            user.TotpStartedUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error is null ? (secret, Totp.OtpAuthUri(urls.HandleDomain(request), user.Username, secret), null) : (null, null, error);
    }

    /// <summary>
    /// Turns the app on once it shows a right code. Answers the new recovery codes, which are shown once (empty when
    /// the account already had some), or null when the code is wrong or no setup was started in <see cref="TotpSetUpLasts"/>.
    /// </summary>
    /// <param name="keepAuthorizationHeader">The session making the change, which stays signed in when this turns two-factor on.</param>
    public async Task<IReadOnlyList<string>?> ConfirmTotpAsync(Guid userId, string? code, string? keepAuthorizationHeader = null, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        IReadOnlyList<string>? codes = null;
        await AccountLock.RunAsync(db, user, async () =>
        {
            // A password reset may have ended the session meanwhile, as when someone takes the account back.
            if (user.TotpEnabledUtc is not null || user.TotpSecret is null || !(DateTimeOffset.UtcNow - user.TotpStartedUtc < TotpSetUpLasts) || !await Passwords.SessionLivesAsync(db, keepAuthorizationHeader, cancellationToken)
                || Totp.Verify(user.TotpSecret, code, user.TotpLastStep, DateTimeOffset.UtcNow) is not { } step)
            {
                return "Refused";
            }

            user.TotpEnabledUtc = DateTimeOffset.UtcNow;
            user.TotpStartedUtc = null;
            user.TotpLastStep = step;
            codes = await EnabledAsync(user, keepAuthorizationHeader, cancellationToken);
            return null;
        }, cancellationToken);
        return codes;
    }

    /// <summary>Turns the app off after checking the password and a second factor. Null on success, otherwise the error.</summary>
    public async Task<string?> DisableTotpAsync(HttpRequest request, Guid userId, string? password, StepUp? stepUp, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        return await ChangeAsync(request, user, password, stepUp, async () =>
        {
            user.TotpSecret = null;
            user.TotpEnabledUtc = null;
            user.TotpLastStep = null;
            await RefreshAsync(user, cancellationToken);
            return null;
        }, cancellationToken);
    }

    // ---- recovery codes ----

    /// <summary>Replaces the recovery codes after checking the password and a second factor: the new codes, or the error.</summary>
    public async Task<(IReadOnlyList<string>? Codes, string? Error)> NewRecoveryCodesAsync(HttpRequest request, Guid userId, string? password, StepUp? stepUp, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        if (!user.TwoFactorEnabled)
        {
            return (null, "Two-factor sign-in is off.");
        }

        IReadOnlyList<string>? codes = null;
        var error = await ChangeAsync(request, user, password, stepUp, async () =>
        {
            codes = ReplaceRecoveryCodes(user.Id);
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error is null ? (codes, null) : (null, error);
    }

    // ---- passkeys ----

    /// <summary>WebAuthn options for registering a new passkey, under a challenge that lasts a few minutes.</summary>
    public async Task<ChallengeStart> BeginPasskeyRegistrationAsync(HttpRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.AsNoTracking().FirstAsync(x => x.Id == userId, cancellationToken);
        var existing = await db.Passkeys.AsNoTracking().Where(x => x.LocalUserId == userId).Select(x => x.CredentialId).ToListAsync(cancellationToken);
        // The server's name is what the browser and password manager show the passkey under.
        var options = Fido2For(request, await new Branding(db).NameAsync(cancellationToken)).RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User
            {
                Id = user.Id.ToByteArray(),
                Name = user.Username,
                DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName
            },
            ExcludeCredentials = [.. existing.Select(id => new PublicKeyCredentialDescriptor(id))],
            // Discoverable, so it can sign in without a username; verified (PIN or biometric), so it's two factors.
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Required,
                UserVerification = UserVerificationRequirement.Required
            },
            AttestationPreference = AttestationConveyancePreference.None
        });

        var json = options.ToJson();
        var token = await NewChallengeAsync(AuthChallengeKind.PasskeyRegistration, userId, json, cancellationToken);
        return new(token, [PasskeyMethod], Parse(json));
    }

    /// <summary>
    /// Checks the browser's answer to a registration challenge and keeps the passkey. A passkey signs in on its own, so
    /// adding one needs the password and, with two-factor on, a second factor. Answers the recovery codes when this
    /// turned two-factor on (otherwise empty), or the error.
    /// </summary>
    /// <param name="keepAuthorizationHeader">The session making the change, which stays signed in when this turns two-factor on.</param>
    public async Task<(Passkey? Passkey, IReadOnlyList<string> RecoveryCodes, string? Error)> FinishPasskeyRegistrationAsync(
        HttpRequest request, Guid userId, string? challenge, string? name, JsonElement credential, string? password, StepUp? stepUp,
        string? keepAuthorizationHeader = null, CancellationToken cancellationToken = default)
    {
        var owner = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        (Passkey? Passkey, IReadOnlyList<string> RecoveryCodes, string? Error) result = (null, [], null);
        var error = await ChangeAsync(request, owner, password, stepUp, async () =>
        {
            // A refusal here is saved too: the challenge is used up, right or wrong.
            result = await KeepPasskeyAsync(request, owner, challenge, name, credential, keepAuthorizationHeader, cancellationToken);
            return null;
        }, cancellationToken);
        return error is null ? result : (null, [], error);
    }

    private async Task<(Passkey? Passkey, IReadOnlyList<string> RecoveryCodes, string? Error)> KeepPasskeyAsync(
        HttpRequest request, LocalUser owner, string? challenge, string? name, JsonElement credential, string? keepAuthorizationHeader, CancellationToken cancellationToken)
    {
        var stored = await TakeChallengeAsync(challenge, AuthChallengeKind.PasskeyRegistration, cancellationToken);
        if (stored is null || stored.LocalUserId != owner.Id)
        {
            await db.SaveChangesAsync(cancellationToken);
            return (null, [], ExpiredChallenge);
        }

        RegisteredPublicKeyCredential registered;
        try
        {
            registered = await Fido2For(request).MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = credential.Deserialize<AuthenticatorAttestationRawResponse>()!,
                OriginalOptions = CredentialCreateOptions.FromJson(stored.OptionsJson!),
                IsCredentialIdUniqueToUserCallback = async (args, ct) =>
                    !await db.Passkeys.IgnoreQueryFilters().AnyAsync(x => x.CredentialId == args.CredentialId, ct)
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is Fido2VerificationException or JsonException or ArgumentException or InvalidOperationException)
        {
            await db.SaveChangesAsync(cancellationToken);
            return (null, [], "The passkey couldn't be checked. Try again.");
        }

        var passkey = new Passkey
        {
            LocalUserId = owner.Id,
            CredentialId = registered.Id,
            PublicKey = registered.PublicKey,
            SignCount = registered.SignCount,
            Name = string.IsNullOrWhiteSpace(name) ? "Passkey" : name.Trim()[..Math.Min(name.Trim().Length, 64)]
        };
        db.Passkeys.Add(passkey);
        var codes = await EnabledAsync(owner, keepAuthorizationHeader, cancellationToken);
        return (passkey, codes, null);
    }

    /// <summary>Removes one of the account's passkeys after checking the password and a second factor. Null on success, otherwise the error.</summary>
    public async Task<string?> RemovePasskeyAsync(HttpRequest request, Guid userId, Guid passkeyId, string? password, StepUp? stepUp, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        return await ChangeAsync(request, user, password, stepUp, async () =>
        {
            var passkey = await db.Passkeys.FirstOrDefaultAsync(x => x.Id == passkeyId && x.LocalUserId == userId, cancellationToken);
            if (passkey is null)
            {
                return "Passkey not found.";
            }

            db.Passkeys.Remove(passkey);
            await RefreshAsync(user, cancellationToken);
            return null;
        }, cancellationToken);
    }

    // ---- signing in ----

    /// <summary>
    /// After the right password for an account with two-factor on: a challenge the second factor answers, with the
    /// methods the account can use.
    /// </summary>
    /// <param name="passwordDigest">The password that was right (<see cref="AuthResult.PasswordDigest"/>): the challenge ends if it changes.</param>
    public Task<ChallengeStart> BeginSecondFactorAsync(HttpRequest request, Guid userId, string? passwordDigest, CancellationToken cancellationToken = default)
        => BeginFactorChallengeAsync(request, userId, AuthChallengeKind.SecondFactor, passwordDigest, cancellationToken);

    /// <summary>
    /// For a signed-in account about to change its two-factor settings: a challenge its second factor answers, with the
    /// methods it can use (none when two-factor is off, when the password alone is asked for).
    /// </summary>
    public Task<ChallengeStart> BeginStepUpAsync(HttpRequest request, Guid userId, CancellationToken cancellationToken = default)
        => BeginFactorChallengeAsync(request, userId, AuthChallengeKind.StepUp, null, cancellationToken);

    private async Task<ChallengeStart> BeginFactorChallengeAsync(HttpRequest request, Guid userId, AuthChallengeKind kind, string? passwordDigest, CancellationToken cancellationToken)
    {
        var user = await db.LocalUsers.AsNoTracking().FirstAsync(x => x.Id == userId, cancellationToken);
        var passkeys = await db.Passkeys.AsNoTracking().Where(x => x.LocalUserId == userId).Select(x => x.CredentialId).ToListAsync(cancellationToken);

        var methods = new List<string>();
        if (user.TotpEnabledUtc is not null)
        {
            methods.Add(TotpMethod);
        }

        string? optionsJson = null;
        if (passkeys.Count > 0)
        {
            methods.Add(PasskeyMethod);
            // As a second factor, touching the key is enough: the password was the first.
            optionsJson = Fido2For(request).GetAssertionOptions(new GetAssertionOptionsParams
            {
                AllowedCredentials = [.. passkeys.Select(id => new PublicKeyCredentialDescriptor(id))],
                UserVerification = UserVerificationRequirement.Preferred
            }).ToJson();
        }

        if (user.TwoFactorEnabled)
        {
            methods.Add(RecoveryCodeMethod);
        }

        var token = await NewChallengeAsync(kind, userId, optionsJson, cancellationToken, passwordDigest);
        return new(token, methods, optionsJson is null ? null : Parse(optionsJson));
    }

    /// <summary>
    /// Answers a second-factor challenge with an app code or a recovery code (<paramref name="code"/>), or a passkey
    /// (<paramref name="credential"/>). A right answer signs in; a challenge takes five wrong ones.
    /// </summary>
    public async Task<AuthResult> FinishSecondFactorAsync(HttpRequest request, string? challenge, string? code, JsonElement? credential, CancellationToken cancellationToken = default)
    {
        var stored = await FindChallengeAsync(challenge, AuthChallengeKind.SecondFactor, cancellationToken);
        if (stored?.LocalUserId is not { } userId)
        {
            return Failed(ExpiredChallenge);
        }

        if (await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken) is not { } user)
        {
            return await FailAttemptAsync(stored, NoMatch, cancellationToken);
        }

        // Holding the account, so answers sent all at once are counted one by one, and a password reset (which ends
        // every session) comes either before this or after it. Wrong answers are saved, so it never refuses.
        var result = Failed(ExpiredChallenge);
        await AccountLock.RunAsync(db, user, async () =>
        {
            await db.Entry(stored).ReloadAsync(cancellationToken);
            if (db.Entry(stored).State == EntityState.Detached || stored.ExpiresUtc <= DateTimeOffset.UtcNow || stored.BoundTo != Passwords.Digest(user.PasswordHash))
            {
                return null;
            }

            if (await TooManyFailuresAsync(userId, cancellationToken))
            {
                result = Failed(TooManyFailures);
                return null;
            }

            if (!await AnswerMatchesAsync(request, stored, user, code, credential, cancellationToken))
            {
                result = await FailAttemptAsync(stored, NoMatch, cancellationToken);
                return null;
            }

            db.AuthChallenges.Remove(stored);
            result = await SignInAsync(user, cancellationToken);
            return null;
        }, cancellationToken);
        return result;
    }

    /// <summary>WebAuthn options for signing in with a passkey alone: no username, the passkey says whose it is.</summary>
    public async Task<ChallengeStart> BeginPasskeySignInAsync(HttpRequest request, CancellationToken cancellationToken = default)
    {
        var json = Fido2For(request).GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = [],
            UserVerification = UserVerificationRequirement.Required
        }).ToJson();
        var token = await NewChallengeAsync(AuthChallengeKind.PasskeySignIn, null, json, cancellationToken);
        return new(token, [PasskeyMethod], Parse(json));
    }

    public async Task<AuthResult> FinishPasskeySignInAsync(HttpRequest request, string? challenge, JsonElement credential, CancellationToken cancellationToken = default)
    {
        var stored = await TakeChallengeAsync(challenge, AuthChallengeKind.PasskeySignIn, cancellationToken);
        if (stored is null)
        {
            return Failed(ExpiredChallenge);
        }

        var passkey = await PasskeyAnswerAsync(request, stored, credential, null, cancellationToken);
        var user = passkey is null ? null : await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == passkey.LocalUserId, cancellationToken);
        if (user is null)
        {
            await db.SaveChangesAsync(cancellationToken);
            return Failed("That passkey isn't registered here.");
        }

        return await SignInAsync(user, cancellationToken);
    }

    // ---- admins ----

    /// <summary>Turns two-factor off for an account that lost its app, passkeys and recovery codes. False when there's no such account.</summary>
    public async Task<bool> ResetAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null)
        {
            return false;
        }

        await AccountLock.RunAsync(db, user, async () =>
        {
            user.TotpSecret = null;
            user.TotpEnabledUtc = null;
            user.TotpLastStep = null;
            db.Passkeys.RemoveRange(await db.Passkeys.Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
            await RefreshAsync(user, cancellationToken);
            return null;
        }, cancellationToken);
        return true;
    }

    // ---- helpers ----

    private const string WrongPassword = "The password is wrong.";
    private const string ExpiredChallenge = "This sign-in has expired. Start again.";
    public const string TooManyFailures = "Too many wrong codes. Wait 15 minutes, then try again.";
    public const string AlreadySetUp = "An authenticator app is already set up. Turn it off first.";
    private const string AccountChanged = "Your account changed meanwhile. Try again.";
    private const string NoMatch = "That didn't match. Try again.";
    private const string StepUpNeeded = "Confirm with a code from your authenticator app, a recovery code or a passkey.";
    private const string CodeAlreadyUsed = "That code has just been used. Wait for the next one.";

    private static AuthResult Failed(string error) => new(false, error, null, null);

    // Makes a change that needs proof, if the account is still as it was when that was checked: the password may have been
    // reset, or two-factor turned on, meanwhile.
    private async Task<string?> ChangeAsync(HttpRequest request, LocalUser user, string? password, StepUp? stepUp, Func<Task<string?>> change, CancellationToken cancellationToken)
    {
        var (proven, hadTwoFactor) = (user.PasswordHash, user.TwoFactorEnabled);
        if (await ProveAsync(request, user, password, stepUp, cancellationToken) is { } error)
        {
            return error;
        }

        return await AccountLock.RunAsync(db, user, async () =>
            user.IsActive && user.TwoFactorEnabled == hadTwoFactor && Passwords.StillMatches(password, proven, user.PasswordHash)
                ? await change()
                : AccountChanged, cancellationToken);
    }

    // The password, then (with two-factor on) an answer to a step-up challenge for this account. Null when both pass.
    public async Task<string?> ProveAsync(HttpRequest request, LocalUser user, string? password, StepUp? stepUp, CancellationToken cancellationToken)
    {
        if (await PasswordChecks.RunAsync(db, user, request.Headers.Authorization, password, WrongPassword, cancellationToken) is { } error)
        {
            return error;
        }

        if (!user.TwoFactorEnabled)
        {
            return null;
        }

        var stored = await FindChallengeAsync(stepUp?.Challenge, AuthChallengeKind.StepUp, cancellationToken);
        if (stored is null || stored.LocalUserId != user.Id)
        {
            return StepUpNeeded;
        }

        // Holding the account, so answers sent all at once are counted one by one. Wrong ones are saved, so the error is
        // kept rather than returned to the lock, which would undo that.
        string? refused = null;
        return await AccountLock.RunAsync(db, user, async () =>
        {
            await db.Entry(stored).ReloadAsync(cancellationToken);
            if (db.Entry(stored).State == EntityState.Detached || stored.ExpiresUtc <= DateTimeOffset.UtcNow)
            {
                return StepUpNeeded;
            }

            if (await TooManyFailuresAsync(user.Id, cancellationToken))
            {
                return TooManyFailures;
            }

            if (!await AnswerMatchesAsync(request, stored, user, stepUp!.Code, stepUp.Credential, cancellationToken))
            {
                refused = (await FailAttemptAsync(stored, NoMatch, cancellationToken)).Error;
                return null;
            }

            db.AuthChallenges.Remove(stored);
            try
            {
                // Saves the code or passkey's use now, so a racing request with the same code fails here.
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                return CodeAlreadyUsed;
            }

            return null;
        }, cancellationToken) ?? refused;
    }

    // A passkey answering the challenge's options, or an app or recovery code.
    private async Task<bool> AnswerMatchesAsync(HttpRequest request, AuthChallenge stored, LocalUser user, string? code, JsonElement? credential, CancellationToken cancellationToken)
        => credential is { } answer
            ? await PasskeyAnswerAsync(request, stored, answer, user.Id, cancellationToken) is not null
            : await CodeMatchesAsync(user, code, cancellationToken);

    // Wrong answers to this account's challenges, sign-in and step-up, in the last FailureWindow.
    private async Task<bool> TooManyFailuresAsync(Guid userId, CancellationToken cancellationToken)
    {
        var since = DateTimeOffset.UtcNow - FailureWindow;
        var failures = await db.AuthChallenges
            .Where(x => x.LocalUserId == userId && x.CreatedUtc > since && (x.Kind == AuthChallengeKind.SecondFactor || x.Kind == AuthChallengeKind.StepUp))
            .SumAsync(x => x.FailedAttempts, cancellationToken);
        return failures >= MaxFailuresPerWindow;
    }

    // Checks an app code first, then a recovery code, which is used up.
    private async Task<bool> CodeMatchesAsync(LocalUser user, string? code, CancellationToken cancellationToken)
    {
        if (user.TotpEnabledUtc is not null && user.TotpSecret is not null
            && Totp.Verify(user.TotpSecret, code, user.TotpLastStep, DateTimeOffset.UtcNow) is { } step)
        {
            user.TotpLastStep = step;
            return true;
        }

        var hash = HashRecoveryCode(code);
        var recovery = hash is null ? null : await db.RecoveryCodes.FirstOrDefaultAsync(x => x.LocalUserId == user.Id && x.CodeHash == hash && x.UsedUtc == null, cancellationToken);
        if (recovery is null)
        {
            return false;
        }

        recovery.UsedUtc = DateTimeOffset.UtcNow;
        return true;
    }

    // The passkey that answered, after checking its signature against the challenge, or null. With
    // expectedUserId, only that account's passkeys count.
    private async Task<Passkey?> PasskeyAnswerAsync(HttpRequest request, AuthChallenge stored, JsonElement credential, Guid? expectedUserId, CancellationToken cancellationToken)
    {
        try
        {
            var assertion = credential.Deserialize<AuthenticatorAssertionRawResponse>();
            if (assertion?.RawId is not { Length: > 0 } credentialId || stored.OptionsJson is null)
            {
                return null;
            }

            var passkey = await db.Passkeys.FirstOrDefaultAsync(x => x.CredentialId == credentialId, cancellationToken);
            if (passkey is null || (expectedUserId is { } userId && passkey.LocalUserId != userId))
            {
                return null;
            }

            var result = await Fido2For(request).MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = assertion,
                OriginalOptions = AssertionOptions.FromJson(stored.OptionsJson),
                StoredPublicKey = passkey.PublicKey,
                StoredSignatureCounter = (uint)passkey.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = (args, _) =>
                    Task.FromResult(args.UserHandle is not { Length: 16 } handle || new Guid(handle) == passkey.LocalUserId)
            }, cancellationToken);

            passkey.SignCount = result.SignCount;
            passkey.LastUsedUtc = DateTimeOffset.UtcNow;
            return passkey;
        }
        catch (Exception ex) when (ex is Fido2VerificationException or JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<AuthResult> SignInAsync(LocalUser user, CancellationToken cancellationToken)
    {
        if (!user.IsActive)
        {
            await db.SaveChangesAsync(cancellationToken);
            return Failed("This account can't sign in.");
        }

        // Saves the challenge's removal and the code or passkey's use along with the session. A request racing this one
        // with the same code loses here: the code's use is a concurrency token.
        string token;
        try
        {
            token = await Passwords.CreateSessionAsync(db, user.Id, authOptions.Value.SessionDays, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return Failed(CodeAlreadyUsed);
        }

        return new(true, null, token, AuthService.BuildAuthUser(user));
    }

    private async Task<AuthResult> FailAttemptAsync(AuthChallenge stored, string error, CancellationToken cancellationToken)
    {
        stored.FailedAttempts++;
        if (stored.FailedAttempts >= MaxFailedAttempts)
        {
            // Ended, but kept until the failure window passes: its wrong answers still count against the account.
            stored.ExpiresUtc = DateTimeOffset.UtcNow;
            error = "Too many tries. Start again.";
        }

        await db.SaveChangesAsync(cancellationToken);
        return Failed(error);
    }

    // Two-factor was just turned on, or stays on: recovery codes are made when the account has none left. Turning it on
    // signs out every other session, which may have been opened with the password alone.
    private async Task<IReadOnlyList<string>> EnabledAsync(LocalUser user, string? keepAuthorizationHeader, CancellationToken cancellationToken)
    {
        if (!user.TwoFactorEnabled)
        {
            var keep = Passwords.SessionHash(keepAuthorizationHeader);
            var now = DateTimeOffset.UtcNow;
            foreach (var session in await db.UserSessions.Where(x => x.LocalUserId == user.Id && x.RevokedUtc == null && x.TokenHash != keep).ToListAsync(cancellationToken))
            {
                session.RevokedUtc = now;
            }

            // So may a change of email address.
            EmailChanges.Drop(db, user);
        }

        user.TwoFactorEnabled = true;
        IReadOnlyList<string> codes = await db.RecoveryCodes.AnyAsync(x => x.LocalUserId == user.Id && x.UsedUtc == null, cancellationToken)
            ? []
            : ReplaceRecoveryCodes(user.Id);
        await db.SaveChangesAsync(cancellationToken);
        return codes;
    }

    // After a factor went away: with none left, two-factor is off and the recovery codes go too.
    private async Task RefreshAsync(LocalUser user, CancellationToken cancellationToken)
    {
        var passkeysLeft = await db.Passkeys.CountAsync(x => x.LocalUserId == user.Id, cancellationToken)
            - db.ChangeTracker.Entries<Passkey>().Count(x => x.State == EntityState.Deleted && x.Entity.LocalUserId == user.Id);
        user.TwoFactorEnabled = user.TotpEnabledUtc is not null || passkeysLeft > 0;
        if (!user.TwoFactorEnabled)
        {
            db.RecoveryCodes.RemoveRange(await db.RecoveryCodes.Where(x => x.LocalUserId == user.Id).ToListAsync(cancellationToken));
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private List<string> ReplaceRecoveryCodes(Guid userId)
    {
        db.RecoveryCodes.RemoveRange(db.RecoveryCodes.Where(x => x.LocalUserId == userId));
        var codes = Enumerable.Range(0, RecoveryCodeCount).Select(_ => NewRecoveryCode()).ToList();
        db.RecoveryCodes.AddRange(codes.Select(code => new RecoveryCode { LocalUserId = userId, CodeHash = HashRecoveryCode(code)! }));
        return codes;
    }

    // Ten base32 characters (50 bits) shown as xxxxx-xxxxx.
    private static string NewRecoveryCode()
    {
        var text = Totp.ToBase32(RandomNumberGenerator.GetBytes(7))[..10].ToLowerInvariant();
        return $"{text[..5]}-{text[5..]}";
    }

    // Case, spaces and dashes don't matter.
    private static string? HashRecoveryCode(string? code)
    {
        var normalized = new string((code ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        return normalized.Length == 10 ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))) : null;
    }

    private async Task<string> NewChallengeAsync(AuthChallengeKind kind, Guid? userId, string? optionsJson, CancellationToken cancellationToken, string? passwordDigest = null)
    {
        var now = DateTimeOffset.UtcNow;
        // Ended challenges stay for the failure window, so their wrong answers keep counting.
        var stale = now - FailureWindow;
        db.AuthChallenges.RemoveRange(await db.AuthChallenges.Where(x => x.ExpiresUtc < stale).ToListAsync(cancellationToken));
        var token = Passwords.NewToken();
        db.AuthChallenges.Add(new AuthChallenge
        {
            TokenHash = Passwords.HashToken(token),
            Kind = kind,
            LocalUserId = userId,
            OptionsJson = optionsJson,
            BoundTo = passwordDigest,
            CreatedUtc = now,
            ExpiresUtc = now + ChallengeLifetime
        });
        await db.SaveChangesAsync(cancellationToken);
        return token;
    }

    private async Task<AuthChallenge?> FindChallengeAsync(string? token, AuthChallengeKind kind, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var hash = Passwords.HashToken(token);
        var now = DateTimeOffset.UtcNow;
        return await db.AuthChallenges.FirstOrDefaultAsync(x => x.TokenHash == hash && x.Kind == kind && x.ExpiresUtc > now, cancellationToken);
    }

    // A WebAuthn challenge is answered once, right or wrong: the browser makes a new signature for a new one.
    private async Task<AuthChallenge?> TakeChallengeAsync(string? token, AuthChallengeKind kind, CancellationToken cancellationToken)
    {
        var stored = await FindChallengeAsync(token, kind, cancellationToken);
        if (stored is not null)
        {
            db.AuthChallenges.Remove(stored);
        }

        return stored;
    }

    private IFido2 Fido2For(HttpRequest request, string rpName = Branding.DefaultName)
    {
        var origin = urls.Base(request);
        var config = new Fido2Configuration
        {
            RPID = new Uri(origin).Host,
            RPName = rpName,
            Origins = new HashSet<string>([origin, .. authOptions.Value.PasskeyOrigins.Select(x => x.TrimEnd('/'))], StringComparer.OrdinalIgnoreCase)
        };
        return fido2Factory?.Invoke(config) ?? new Fido2(config, null!);
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
