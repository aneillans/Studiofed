namespace Studiofed.Web.Models;

/// <summary>A one-time code for signing in when the authenticator app and passkeys are out of reach. Only its hash is kept.</summary>
public sealed class RecoveryCode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }
    public string CodeHash { get; set; } = string.Empty;
    public DateTimeOffset? UsedUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A WebAuthn credential (passkey or security key) registered to an account.</summary>
public sealed class Passkey
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }
    public byte[] CredentialId { get; set; } = [];
    public byte[] PublicKey { get; set; } = [];

    /// <summary>The authenticator's signature counter at its last use; a counter that goes backwards means a clone.</summary>
    public long SignCount { get; set; }

    /// <summary>A name the owner chose, such as "Laptop".</summary>
    public string Name { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedUtc { get; set; }
}

public enum AuthChallengeKind
{
    /// <summary>The password was right; a code or passkey finishes signing in.</summary>
    SecondFactor,

    /// <summary>Signing in with a passkey alone.</summary>
    PasskeySignIn,

    /// <summary>Registering a new passkey.</summary>
    PasskeyRegistration,

    /// <summary>A signed-in account proving a second factor again before changing its two-factor settings.</summary>
    StepUp,

    /// <summary>Not a challenge: a wrong password given by a signed-in account, kept to be counted (see <see cref="Services.PasswordChecks"/>).</summary>
    PasswordCheck
}

/// <summary>
/// A sign-in or registration in progress. The client holds the token; only its hash is kept. A challenge is used once,
/// expires after a few minutes, and takes a few wrong answers at most.
/// </summary>
public sealed class AuthChallenge
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TokenHash { get; set; } = string.Empty;
    public AuthChallengeKind Kind { get; set; }

    /// <summary>Who it's for; null for a passkey sign-in, where the passkey says.</summary>
    public Guid? LocalUserId { get; set; }

    /// <summary>The WebAuthn options sent to the browser, which the answer is checked against.</summary>
    public string? OptionsJson { get; set; }

    /// <summary>
    /// For <see cref="AuthChallengeKind.SecondFactor"/>, the password it was started with
    /// (<see cref="Services.Passwords.Digest"/>); for <see cref="AuthChallengeKind.PasswordCheck"/>, the session that
    /// tried (<see cref="Services.Passwords.SessionHash"/>).
    /// </summary>
    public string? BoundTo { get; set; }
    public int FailedAttempts { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresUtc { get; set; }
}
