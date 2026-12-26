namespace Studiofed.Web.Models;

/// <summary>
/// An account on another server that staff blocked, or limited (<see cref="ShadowSilence"/>). Everything from a blocked
/// one is refused and hidden. A limited one is treated as if its whole server were
/// (<see cref="DomainBlockSeverity.Silence"/>).
/// </summary>
public sealed class BlockedUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RemoteActorId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;

    /// <summary>Limited, not blocked: out of public timelines, and its follows need approval.</summary>
    public bool ShadowSilence { get; set; }

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ModerationReport
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ReporterUsername { get; set; } = string.Empty;
    public string? TargetActorId { get; set; }
    public Guid? TargetPostId { get; set; }

    /// <summary>The posts and comments a report from another server names, all by <see cref="TargetActorId"/>.</summary>
    public List<Guid> TargetPostIds { get; set; } = [];
    public List<Guid> TargetCommentIds { get; set; } = [];
    public string Reason { get; set; } = string.Empty;
    public string Status { get; set; } = "open";
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ResolvedUtc { get; set; }
}

