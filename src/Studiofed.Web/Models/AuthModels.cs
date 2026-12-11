namespace Studiofed.Web.Models;

public sealed class UserSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RevokedUtc { get; set; }
}

public sealed class PasswordResetToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? UsedUtc { get; set; }
}

