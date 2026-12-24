using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// Whether the instance takes part in relays: sends public posts to them and handles their requests. Kept in the
/// database (shared by every replica, kept across restarts); until an admin sets it, Federation:RelayEnabled.
/// </summary>
public interface IRelayParticipationStore
{
    Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default);
    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
}

public interface IRelaySubscriptionRepository
{
    /// <summary>Whether <paramref name="actorId"/> is a relay we follow, or one on the server of a relay that hasn't answered our Follow yet.</summary>
    Task<bool> IsFollowedAsync(string actorId, CancellationToken cancellationToken = default);

    /// <summary>The inboxes of relays that get no posts now: ones that only followed us, or haven't accepted yet.</summary>
    Task<IReadOnlyList<string>> ListUnusedInboxesAsync(CancellationToken cancellationToken = default);

    /// <summary>Removes a relay that only followed us. One we follow stays until an admin unsubscribes or it rejects our Follow.</summary>
    Task<bool> RemoveFollowerAsync(string relayActorId, CancellationToken cancellationToken = default);

    /// <summary>The relays we follow that have accepted: the only ones that get posts or bring any in.</summary>
    Task<IReadOnlyList<RelaySubscription>> ListActiveAsync(int limit, CancellationToken cancellationToken = default);
}

public interface IRelayService
{
    /// <summary>The instance actor (see <see cref="InstanceActor"/>), publishing its own key as /actor#main-key.</summary>
    object BuildRelayActor(HttpRequest request, string? publicKeyPem);
    Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Relays that get no posts now but may have been sent some before, so are still told when one is taken away. The
    /// default (for test doubles) knows of none.
    /// </summary>
    Task<IReadOnlyList<string>> ListUnusedRelayInboxesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
    Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default);
}

