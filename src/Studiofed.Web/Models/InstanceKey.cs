namespace Studiofed.Web.Models;

/// <summary>
/// The instance actor's key pair (there is one row). Kept apart from every user's keys, so the instance's
/// identity doesn't depend on any account.
/// </summary>
public sealed class InstanceKey
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;
    public string PublicKeyPem { get; set; } = string.Empty;
    public string PrivateKeyPem { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
