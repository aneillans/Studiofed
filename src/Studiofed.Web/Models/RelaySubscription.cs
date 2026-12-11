namespace Studiofed.Web.Models;

public sealed class RelaySubscription
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RelayActorId { get; set; } = string.Empty;
    public string RelayInbox { get; set; } = string.Empty;
    public bool Approved { get; set; } = true;

    /// <summary>
    /// The Follow we sent, when we subscribed to the relay (Mastodon-style relays) rather than it following us. Until
    /// the relay accepts it, <see cref="Approved"/> is false and <see cref="RelayActorId"/> holds the inbox.
    /// </summary>
    public string? FollowActivityId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

