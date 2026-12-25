using System.Security.Cryptography;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public sealed class AuthService(
    AppDbContext dbContext,
    IUserRepository userRepository,
    IOptions<AuthOptions> authOptions,
    IEmailNotificationService emailNotificationService,
    ILogger<AuthService> logger) : IAuthService
{
    /// <summary>How often one account can be sent a password reset email.</summary>
    public static readonly TimeSpan PasswordResetCooldown = TimeSpan.FromMinutes(5);

    // Checked when there's no account (or no password) to check against, so a wrong username costs as much time as
    // a wrong password and the timing doesn't say which usernames exist.
    private static readonly Lazy<string> DummyHash = new(() => Passwords.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))));

    public async Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default)
    {
        var normalized = usernameOrEmail.Trim();
        LocalUser? user;
        if (normalized.Contains('@'))
        {
            user = await userRepository.FindByEmailAsync(normalized.ToLowerInvariant(), cancellationToken);
        }
        else
        {
            user = await userRepository.FindIncludingInactiveAsync(normalized, cancellationToken);
        }

        // One hash check whatever the account's state, so the time taken doesn't say whether the username exists.
        var storedHash = user?.PasswordHash;
        var hasPassword = !string.IsNullOrWhiteSpace(storedHash);
        var passwordMatches = VerifyPassword(password, hasPassword ? storedHash! : DummyHash.Value) && hasPassword;

        if (user is { SuspendedUtc: not null, DeletedUtc: null } && passwordMatches)
        {
            return new AuthResult(false, "This account has been suspended.", null, null);
        }

        if (user is null || !user.IsActive || !passwordMatches)
        {
            // Not an account yet, but perhaps a sign-up still waiting on something: say what, to whoever knows its password.
            if (await PendingSignUpAsync(normalized, password, cancellationToken) is { } pending)
            {
                return pending;
            }

            return new AuthResult(false, "Invalid username/email or password.", null, null);
        }

        // Accounts imported from Pixelfed arrive with its bcrypt hashes; the first sign-in moves them to ours.
        if (IsBcrypt(storedHash!))
        {
            var ours = HashPassword(password);
            var replaced = await AccountLock.RunAsync(dbContext, user, async () =>
            {
                if (!Passwords.StillMatches(password, storedHash, user.PasswordHash))
                {
                    return "Invalid username/email or password.";
                }

                // Another sign-in may have done it already.
                if (user.PasswordHash == storedHash)
                {
                    user.PasswordHash = ours;
                    await userRepository.UpdateAsync(user, cancellationToken);
                }

                return null;
            }, cancellationToken);
            if (replaced is not null)
            {
                return new AuthResult(false, replaced, null, null);
            }
        }

        // No session yet: the second factor finishes signing in. The user goes back to the caller, never to the client.
        if (user.TwoFactorEnabled)
        {
            return new AuthResult(false, "Enter a code from your authenticator app or a recovery code, or use a passkey.", null, BuildAuthUser(user), SignUpCodes.TwoFactorRequired);
        }

        var token = await CreateSessionTokenAsync(user.Id, cancellationToken);
        var authUser = BuildAuthUser(user);
        return new AuthResult(true, null, token, authUser);
    }

    private async Task<AuthResult?> PendingSignUpAsync(string usernameOrEmail, string password, CancellationToken cancellationToken)
    {
        var lowered = usernameOrEmail.ToLowerInvariant();
        var signUps = dbContext.SignUps.AsNoTracking();
        var signUp = lowered.Contains('@')
            ? await signUps.FirstOrDefaultAsync(x => x.Email == lowered, cancellationToken)
            : await signUps.FirstOrDefaultAsync(x => x.NormalizedUsername == lowered, cancellationToken);
        if (signUp is null || !VerifyPassword(password, signUp.PasswordHash))
        {
            return null;
        }

        return signUp.EmailConfirmedUtc is null
            ? new AuthResult(false, "Confirm your email address first: follow the link in the email we sent.", null, null, SignUpCodes.EmailUnconfirmed)
            : signUp.State == SignUpState.AwaitingInfo
                ? new AuthResult(false, "We've asked you a question about your application: check your email.", null, null, SignUpCodes.AwaitingInfo)
                : new AuthResult(false, "Your account is waiting for an admin's approval. You'll get an email when it's ready.", null, null, SignUpCodes.PendingApproval);
    }

    public async Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader) || !authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rawToken = authorizationHeader["Bearer ".Length..].Trim();
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return null;
        }

        var tokenHash = HashToken(rawToken);
        var now = DateTimeOffset.UtcNow;
        Guid? userId;
        if (rawToken.StartsWith(AppAuthorizations.AccessPrefix, StringComparison.Ordinal))
        {
            // An app's or personal token. What it may do is checked by AppScopeFilter before any action runs.
            userId = (await dbContext.AppTokens
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.AccessTokenHash == tokenHash && x.RevokedUtc == null && (x.AccessExpiresUtc == null || x.AccessExpiresUtc > now), cancellationToken))?.LocalUserId;
        }
        else
        {
            userId = (await dbContext.UserSessions
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.TokenHash == tokenHash && x.RevokedUtc == null && x.ExpiresUtc > now, cancellationToken))?.LocalUserId;
        }

        if (userId is null)
        {
            return null;
        }

        var user = await userRepository.FindByIdAsync(userId.Value, cancellationToken);
        if (user is null)
        {
            return null;
        }

        return BuildAuthUser(user);
    }

    public async Task LogoutAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader) || !authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var tokenHash = HashToken(authorizationHeader["Bearer ".Length..].Trim());
        var session = await dbContext.UserSessions.FirstOrDefaultAsync(x => x.TokenHash == tokenHash && x.RevokedUtc == null, cancellationToken);
        if (session is not null)
        {
            session.RevokedUtc = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<string?> ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, string? keepAuthorizationHeader = null, CancellationToken cancellationToken = default)
    {
        var user = await userRepository.FindByIdAsync(userId, cancellationToken);
        if (user is null || string.IsNullOrWhiteSpace(user.PasswordHash) || !VerifyPassword(currentPassword, user.PasswordHash))
        {
            return "Your current password isn't right.";
        }

        if (newPassword.Length < authOptions.Value.MinPasswordLength)
        {
            return $"Password must be at least {authOptions.Value.MinPasswordLength} characters.";
        }

        // Every other session ends; the one that made the change stays signed in.
        var keep = keepAuthorizationHeader is { } header && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? HashToken(header["Bearer ".Length..].Trim())
            : null;
        var proven = user.PasswordHash;
        var hash = HashPassword(newPassword);
        return await AccountLock.RunAsync(dbContext, user, async () =>
        {
            // It may have been reset while the old one was being checked.
            if (!Passwords.StillMatches(currentPassword, proven, user.PasswordHash))
            {
                return "Your current password isn't right.";
            }

            user.PasswordHash = hash;
            // Whoever started it may have known the old password.
            EmailChanges.Drop(dbContext, user);
            await userRepository.UpdateAsync(user, cancellationToken);
            await EndResetLinksAsync(user.Id, cancellationToken);
            await RevokeSessionsAsync(user.Id, keep, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    public async Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default)
    {
        var normalized = usernameOrEmail.Trim();
        LocalUser? user;
        if (normalized.Contains('@'))
        {
            user = await userRepository.FindByEmailAsync(normalized.ToLowerInvariant(), cancellationToken);
        }
        else
        {
            user = await userRepository.FindByUsernameAsync(normalized, cancellationToken);
        }

        if (user is null || !user.IsActive)
        {
            return null;
        }

        var rawToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var tokenHash = HashToken(rawToken);
        var expires = DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(authOptions.Value.PasswordResetMinutes, 5, 120));

        var address = user.Email;
        var skipped = await AccountLock.RunAsync(dbContext, user, async () =>
        {
            // A link mustn't go to an address the account has just left.
            if (user.Email != address || !user.IsActive)
            {
                return "the account changed meanwhile";
            }

            // One email per account per cooldown, however often the form is sent: it can't be used to flood an inbox.
            var since = DateTimeOffset.UtcNow - PasswordResetCooldown;
            if (await dbContext.PasswordResetTokens.AnyAsync(x => x.LocalUserId == user.Id && x.CreatedUtc > since, cancellationToken))
            {
                return $"one was sent in the last {PasswordResetCooldown.TotalMinutes} minutes";
            }

            dbContext.PasswordResetTokens.Add(new PasswordResetToken
            {
                LocalUserId = user.Id,
                TokenHash = tokenHash,
                ExpiresUtc = expires
            });
            await emailNotificationService.QueuePasswordResetAsync(user, rawToken, expires, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (skipped is not null)
        {
            logger.LogInformation("Password reset for user {Username} skipped: {Reason}", user.Username, skipped);
            return null;
        }

        logger.LogInformation("Created password reset token for user {Username}", user.Username);

        return authOptions.Value.ExposePasswordResetTokenInResponse ? rawToken : null;
    }

    public async Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default)
    {
        if (newPassword.Length < authOptions.Value.MinPasswordLength)
        {
            return false;
        }

        var user = await userRepository.FindByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return false;
        }

        var hash = HashPassword(newPassword);
        await AccountLock.RunAsync(dbContext, user, async () =>
        {
            user.PasswordHash = hash;
            // Whoever started it may have known the old password.
            EmailChanges.Drop(dbContext, user);
            await userRepository.UpdateAsync(user, cancellationToken);
            await EndResetLinksAsync(user.Id, cancellationToken);
            await RevokeSessionsAsync(user.Id, keepTokenHash: null, cancellationToken, includeApps: true);
            await dbContext.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        logger.LogInformation("Password set for user {Username} via ops API.", user.Username);
        return true;
    }

    public async Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(resetToken) || newPassword.Length < authOptions.Value.MinPasswordLength)
        {
            return false;
        }

        var tokenHash = HashToken(resetToken);
        var now = DateTimeOffset.UtcNow;

        var reset = await dbContext.PasswordResetTokens
            .FirstOrDefaultAsync(x => x.TokenHash == tokenHash && x.UsedUtc == null && x.ExpiresUtc > now, cancellationToken);

        if (reset is null)
        {
            return false;
        }

        var user = await userRepository.FindByIdAsync(reset.LocalUserId, cancellationToken);
        if (user is null)
        {
            return false;
        }

        var hash = HashPassword(newPassword);
        return await AccountLock.RunAsync(dbContext, user, async () =>
        {
            // Links stop working once the account's password or address changes.
            await dbContext.Entry(reset).ReloadAsync(cancellationToken);
            if (reset.UsedUtc is not null || user.DeletedUtc is not null)
            {
                return "The link no longer works.";
            }

            user.PasswordHash = hash;
            // Whoever started it may have known the old password.
            EmailChanges.Drop(dbContext, user);
            await userRepository.UpdateAsync(user, cancellationToken);
            await EndResetLinksAsync(user.Id, cancellationToken);
            // A reset is often how someone takes an account back: sign it out everywhere.
            await RevokeSessionsAsync(user.Id, keepTokenHash: null, cancellationToken, includeApps: true);
            await dbContext.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken) is null;
    }

    // As on Mastodon, however the password changed: someone else may hold a link that was sent earlier.
    private async Task EndResetLinksAsync(Guid userId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var reset in await dbContext.PasswordResetTokens.Where(x => x.LocalUserId == userId && x.UsedUtc == null).ToListAsync(cancellationToken))
        {
            reset.UsedUtc = now;
        }
    }

    // Ends the account's sessions but one. A password reset or an admin setting the password (account recovery) also
    // ends every app's and personal token; changing it while signed in leaves them, as on Mastodon.
    private async Task RevokeSessionsAsync(Guid userId, string? keepTokenHash, CancellationToken cancellationToken, bool includeApps = false)
    {
        var now = DateTimeOffset.UtcNow;
        var sessions = await dbContext.UserSessions
            .Where(x => x.LocalUserId == userId && x.RevokedUtc == null && x.TokenHash != keepTokenHash)
            .ToListAsync(cancellationToken);
        foreach (var session in sessions)
        {
            session.RevokedUtc = now;
        }

        if (includeApps)
        {
            await AppAuthorizations.EndAccessAsync(dbContext, userId, cancellationToken);
        }
    }

    private Task<string> CreateSessionTokenAsync(Guid userId, CancellationToken cancellationToken)
        => Passwords.CreateSessionAsync(dbContext, userId, authOptions.Value.SessionDays, cancellationToken);

    private static string HashPassword(string password) => Passwords.Hash(password);

    private static bool VerifyPassword(string password, string storedHash) => Passwords.Verify(password, storedHash);

    private static bool IsBcrypt(string storedHash) => Passwords.IsBcrypt(storedHash);

    private static string HashToken(string rawToken) => Passwords.HashToken(rawToken);

    internal static AuthUser BuildAuthUser(LocalUser user)
        => new(
            user.Id,
            user.Username,
            user.Email,
            user.Role,
            MediaUrls.ResolveAvatarUrl(user.Username, user.IconUrl),
            user.ShowSensitiveMedia,
            user.ExpandContentWarnings,
            user.MarkSensitiveByDefault,
            user.DefaultLicense.Info().Code,
            user.MovedToUri,
            user.AutoPlayAnimations,
            user.TwoFactorEnabled,
            MediaUrls.ResolveHeaderUrl(user.Username, user.ImageUrl));
}
