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
/// Two-factor sign-in: an authenticator app (TOTP), passkeys, and one-time recovery codes. With either an app or a
/// passkey set up, a password alone no longer signs in: <see cref="BeginSecondFactorAsync"/> opens a challenge, which
/// a code or a passkey answers. A passkey can also sign in on its own (it's already two factors: the device and its
/// PIN or biometric). Admins must have two-factor sign-in, and until they do their sessions can only set it up.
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

    public async Task<TwoFactorStatus> StatusAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.AsNoTracking().FirstAsync(x => x.Id == userId, cancellationToken);
        var passkeys = await db.Passkeys.AsNoTracking().Where(x => x.LocalUserId == userId).OrderBy(x => x.CreatedUtc).ToListAsync(cancellationToken);
        var codes = await db.RecoveryCodes.CountAsync(x => x.LocalUserId == userId && x.UsedUtc == null, cancellationToken);
        return new(user.TwoFactorEnabled, user.TotpEnabledUtc is not null, codes, passkeys, user.IsAdmin && !user.TwoFactorEnabled);
    }

    // ---- the authenticator app ----

    /// <summary>
    /// Starts setting up an authenticator app: a new secret, and its otpauth:// URI for a QR code. Nothing changes for
    /// signing in until <see cref="ConfirmTotpAsync"/> gets a code from it. Null when an app is already set up.
    /// </summary>
    public async Task<(string Secret, string Uri)?> BeginTotpAsync(HttpRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        if (user.TotpEnabledUtc is not null)
        {
            return null;
        }

        user.TotpSecret = Totp.NewSecret();
        await db.SaveChangesAsync(cancellationToken);
        return (user.TotpSecret, Totp.OtpAuthUri(urls.HandleDomain(request), user.Username, user.TotpSecret));
    }

    /// <summary>
    /// Turns the app on once it shows a right code. Answers the new recovery codes, which are shown once (empty when
    /// the account already had some), or null when the code is wrong or no setup was started.
    /// </summary>
    public async Task<IReadOnlyList<string>?> ConfirmTotpAsync(Guid userId, string? code, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        if (user.TotpEnabledUtc is not null || user.TotpSecret is null
            || Totp.Verify(user.TotpSecret, code, user.TotpLastStep, DateTimeOffset.UtcNow) is not { } step)
        {
            return null;
        }

        user.TotpEnabledUtc = DateTimeOffset.UtcNow;
        user.TotpLastStep = step;
        return await EnabledAsync(user, cancellationToken);
    }

    /// <summary>Turns the app off after checking the password. Null on success, otherwise the error.</summary>
    public async Task<string?> DisableTotpAsync(Guid userId, string? password, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        if (!PasswordMatches(user, password))
        {
            return WrongPassword;
        }

        user.TotpSecret = null;
        user.TotpEnabledUtc = null;
        user.TotpLastStep = null;
        await RefreshAsync(user, cancellationToken);
        return null;
    }

    // ---- recovery codes ----

    /// <summary>Replaces the recovery codes after checking the password. Null when the password is wrong or two-factor is off.</summary>
    public async Task<IReadOnlyList<string>?> NewRecoveryCodesAsync(Guid userId, string? password, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        if (!user.TwoFactorEnabled || !PasswordMatches(user, password))
        {
            return null;
        }

        var codes = ReplaceRecoveryCodes(user.Id);
        await db.SaveChangesAsync(cancellationToken);
        return codes;
    }

    // ---- passkeys ----

    /// <summary>WebAuthn options for registering a new passkey, under a challenge that lasts a few minutes.</summary>
    public async Task<ChallengeStart> BeginPasskeyRegistrationAsync(HttpRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.AsNoTracking().FirstAsync(x => x.Id == userId, cancellationToken);
        var existing = await db.Passkeys.AsNoTracking().Where(x => x.LocalUserId == userId).Select(x => x.CredentialId).ToListAsync(cancellationToken);
        var options = Fido2For(request).RequestNewCredential(new RequestNewCredentialParams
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
    /// Checks the browser's answer to a registration challenge and keeps the passkey. Answers the recovery codes when
    /// this turned two-factor on (otherwise empty), or the error.
    /// </summary>
    public async Task<(Passkey? Passkey, IReadOnlyList<string> RecoveryCodes, string? Error)> FinishPasskeyRegistrationAsync(
        HttpRequest request, Guid userId, string? challenge, string? name, JsonElement credential, CancellationToken cancellationToken = default)
    {
        var stored = await TakeChallengeAsync(challenge, AuthChallengeKind.PasskeyRegistration, cancellationToken);
        if (stored is null || stored.LocalUserId != userId)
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
            LocalUserId = userId,
            CredentialId = registered.Id,
            PublicKey = registered.PublicKey,
            SignCount = registered.SignCount,
            Name = string.IsNullOrWhiteSpace(name) ? "Passkey" : name.Trim()[..Math.Min(name.Trim().Length, 64)]
        };
        db.Passkeys.Add(passkey);
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        var codes = await EnabledAsync(user, cancellationToken);
        return (passkey, codes, null);
    }

    /// <summary>Removes one of the account's passkeys after checking the password. Null on success, otherwise the error.</summary>
    public async Task<string?> RemovePasskeyAsync(Guid userId, Guid passkeyId, string? password, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        if (!PasswordMatches(user, password))
        {
            return WrongPassword;
        }

        var passkey = await db.Passkeys.FirstOrDefaultAsync(x => x.Id == passkeyId && x.LocalUserId == userId, cancellationToken);
        if (passkey is null)
        {
            return "Passkey not found.";
        }

        db.Passkeys.Remove(passkey);
        await RefreshAsync(user, cancellationToken);
        return null;
    }

    // ---- signing in ----

    /// <summary>
    /// After the right password for an account with two-factor on: a challenge the second factor answers, with the
    /// methods the account can use.
    /// </summary>
    public async Task<ChallengeStart> BeginSecondFactorAsync(HttpRequest request, Guid userId, CancellationToken cancellationToken = default)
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

        methods.Add(RecoveryCodeMethod);
        var token = await NewChallengeAsync(AuthChallengeKind.SecondFactor, userId, optionsJson, cancellationToken);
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

        var user = await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        var passed = user is not null && (credential is { } answer
            ? await PasskeyAnswerAsync(request, stored, answer, userId, cancellationToken) is not null
            : await CodeMatchesAsync(user, code, cancellationToken));
        if (!passed)
        {
            return await FailAttemptAsync(stored, "That didn't match. Try again.", cancellationToken);
        }

        db.AuthChallenges.Remove(stored);
        return await SignInAsync(user!, cancellationToken);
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

        user.TotpSecret = null;
        user.TotpEnabledUtc = null;
        user.TotpLastStep = null;
        db.Passkeys.RemoveRange(await db.Passkeys.Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        await RefreshAsync(user, cancellationToken);
        return true;
    }

    // ---- helpers ----

    private const string WrongPassword = "The password is wrong.";
    private const string ExpiredChallenge = "This sign-in has expired. Start again.";

    private static AuthResult Failed(string error) => new(false, error, null, null);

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

        // Saves the challenge's removal and the code or passkey's use along with the session.
        var token = await Passwords.CreateSessionAsync(db, user.Id, authOptions.Value.SessionDays, cancellationToken);
        return new(true, null, token, AuthService.BuildAuthUser(user));
    }

    private async Task<AuthResult> FailAttemptAsync(AuthChallenge stored, string error, CancellationToken cancellationToken)
    {
        stored.FailedAttempts++;
        if (stored.FailedAttempts >= MaxFailedAttempts)
        {
            db.AuthChallenges.Remove(stored);
            error = "Too many tries. Sign in again.";
        }

        await db.SaveChangesAsync(cancellationToken);
        return Failed(error);
    }

    // Two-factor was just turned on, or stays on: recovery codes are made when the account has none left.
    private async Task<IReadOnlyList<string>> EnabledAsync(LocalUser user, CancellationToken cancellationToken)
    {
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

    private static bool PasswordMatches(LocalUser user, string? password)
        => !string.IsNullOrEmpty(password) && !string.IsNullOrWhiteSpace(user.PasswordHash) && Passwords.Verify(password, user.PasswordHash);

    private async Task<string> NewChallengeAsync(AuthChallengeKind kind, Guid? userId, string? optionsJson, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        db.AuthChallenges.RemoveRange(await db.AuthChallenges.Where(x => x.ExpiresUtc < now).ToListAsync(cancellationToken));
        var token = Passwords.NewToken();
        db.AuthChallenges.Add(new AuthChallenge
        {
            TokenHash = Passwords.HashToken(token),
            Kind = kind,
            LocalUserId = userId,
            OptionsJson = optionsJson,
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

    private IFido2 Fido2For(HttpRequest request)
    {
        var origin = urls.Base(request);
        var config = new Fido2Configuration
        {
            RPID = new Uri(origin).Host,
            RPName = "Studiofed",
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
