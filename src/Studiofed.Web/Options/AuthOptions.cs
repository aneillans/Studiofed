namespace Studiofed.Web.Options;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public int MinPasswordLength { get; set; } = 12;

    /// <summary>Why a new password can't be used, or null when it can.</summary>
    public string? RefusePassword(string password)
        => password.Length < MinPasswordLength ? $"Password must be at least {MinPasswordLength} characters." : null;

    public bool ExposePasswordResetTokenInResponse { get; set; }
    public int SessionDays { get; set; } = 7;
    public int PasswordResetMinutes { get; set; } = 30;

    /// <summary>Sign-in attempts (passwords, codes, passkeys) allowed per client address per minute.</summary>
    public int SignInAttemptsPerMinute { get; set; } = 10;

    /// <summary>
    /// Origins besides Federation:PublicBaseUrl's that passkeys may be used from, such as http://localhost:5173 for
    /// the SPA's dev server. A passkey belongs to PublicBaseUrl's host (or the request's, when it's unset).
    /// </summary>
    public string[] PasskeyOrigins { get; set; } = [];
}

