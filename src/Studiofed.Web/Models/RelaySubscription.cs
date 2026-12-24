using System.Linq.Expressions;

namespace Studiofed.Web.Models;

public sealed class RelaySubscription
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RelayActorId { get; set; } = string.Empty;
    public string RelayInbox { get; set; } = string.Empty;
    public bool Approved { get; set; } = true;

    /// <summary>
    /// The Follow we sent when an admin subscribed to the relay. Until the relay accepts it, <see cref="Approved"/> is
    /// false and <see cref="RelayActorId"/> holds the inbox. Null for one that only followed us, which older versions
    /// kept: it isn't used until an admin subscribes to it.
    /// </summary>
    public string? FollowActivityId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>A relay we follow that has accepted.</summary>
    public static readonly Expression<Func<RelaySubscription, bool>> IsActive = x => x.Approved && x.FollowActivityId != null;
}

