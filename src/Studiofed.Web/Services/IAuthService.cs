using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IAuthService
{
    Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default);
    Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default);

    /// <summary>Ends the session behind the bearer token, so it stops working everywhere it was copied.</summary>
    Task LogoutAsync(string? authorizationHeader, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Ends the session whose token has this SHA-256 (in hex), which can't be used for anything else.</summary>
    Task EndSessionAsync(string? session, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Changes a signed-in user's password after checking the current one, and ends their other sessions (all but
    /// the one in <paramref name="keepAuthorizationHeader"/>). Null on success, otherwise the error.
    /// </summary>
    Task<string?> ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, string? keepAuthorizationHeader = null, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>("Not supported.");
    Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default);
    Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default);
    Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default);
}

/// <summary>The signed-in account, with the viewing and posting preferences the app needs on every page.</summary>
public sealed record AuthUser(
    Guid Id,
    string Username,
    string? Email,
    UserRole Role,
    string? IconUrl,
    bool ShowSensitiveMedia = false,
    bool ExpandContentWarnings = false,
    bool MarkSensitiveByDefault = false,
    string DefaultLicense = "all-rights-reserved",
    string? MovedToUri = null,
    bool AutoPlayAnimations = false,
    bool TwoFactorEnabled = false,
    string? HeaderUrl = null)
{
    public bool IsAdmin => Role == UserRole.Admin;

    /// <summary>A moderator or an admin.</summary>
    public bool IsStaff => Role != UserRole.User;

    /// <summary>A moderator or admin without two-factor sign-in: until it's set up, the account can do nothing else.</summary>
    public bool TwoFactorRequired => IsStaff && !TwoFactorEnabled;
}

/// <summary>The outcome of signing in. <paramref name="Code"/> says why a sign-up can't sign in yet (see <see cref="SignUpCodes"/>).
/// <paramref name="PasswordDigest"/> is the password's, when a second factor has to follow. It never goes to the client.</summary>
public sealed record AuthResult(bool Success, string? Error, string? AccessToken, AuthUser? User, string? Code = null, string? PasswordDigest = null);

public static class SignUpCodes
{
    public const string EmailUnconfirmed = "email_unconfirmed";
    public const string PendingApproval = "pending_approval";
    public const string AwaitingInfo = "awaiting_info";

    /// <summary>The password was right; a code or passkey must follow (see <see cref="TwoFactor"/>).</summary>
    public const string TwoFactorRequired = "two_factor_required";
}

