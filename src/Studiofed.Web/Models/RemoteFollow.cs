namespace Studiofed.Web.Models;

public enum RemoteFollowState
{
    Pending = 0,
    Accepted = 1
}

/// <summary>A local user following someone on another server. Pending until their server sends Accept.</summary>
public sealed class RemoteFollow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }
    public Guid RemoteActorId { get; set; }
    public RemoteActor? RemoteActor { get; set; }

    /// <summary>The id of the Follow we sent, which their Accept or Reject refers to.</summary>
    public string FollowActivityId { get; set; } = string.Empty;
    public RemoteFollowState State { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? AcceptedUtc { get; set; }
}
