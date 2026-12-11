namespace Studiofed.Web.Models;

public sealed class BlockedUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RemoteActorId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public bool ShadowSilence { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ModerationReport
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ReporterUsername { get; set; } = string.Empty;
    public string? TargetActorId { get; set; }
    public Guid? TargetPostId { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string Status { get; set; } = "open";
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ResolvedUtc { get; set; }
}

