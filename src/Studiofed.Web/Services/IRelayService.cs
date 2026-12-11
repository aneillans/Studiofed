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
    Task<RelaySubscription> UpsertAsync(string relayActorId, string relayInbox, CancellationToken cancellationToken = default);
    Task<bool> RemoveAsync(string relayActorId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RelaySubscription>> ListApprovedAsync(int limit, CancellationToken cancellationToken = default);
}

public interface IRelayService
{
    /// <summary>The instance actor (see <see cref="InstanceActor"/>), publishing its own key as /actor#main-key.</summary>
    object BuildRelayActor(HttpRequest request, string? publicKeyPem);
    Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default);
}

