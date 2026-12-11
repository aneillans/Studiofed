namespace Studiofed.Web.Models;

/// <summary>
/// A boost (ActivityPub Announce) of a remote post by a remote account someone here follows. The post is kept while
/// its author is followed or it has at least one boost, and the boost shows in the booster's followers' feeds.
/// </summary>
public sealed class RemoteBoost
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RemotePostId { get; set; }
    public RemotePost? RemotePost { get; set; }

    /// <summary>The account that boosted it.</summary>
    public Guid BoosterId { get; set; }
    public RemoteActor? Booster { get; set; }

    /// <summary>The Announce's id, which an Undo names.</summary>
    public string ActivityId { get; set; } = string.Empty;

    /// <summary>When it was boosted, by the booster's server, but never later than when it arrived.</summary>
    public DateTimeOffset BoostedUtc { get; set; } = DateTimeOffset.UtcNow;
}
