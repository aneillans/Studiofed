using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IFederationDeliveryService
{
    /// <summary>Claims a batch and delivers it one at a time. The background worker delivers in parallel instead.</summary>
    Task<int> DeliverPendingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes up to <paramref name="batchSize"/> activities that are due, held from other replicas for long enough to
    /// deliver them, oldest first.
    /// </summary>
    Task<IReadOnlyList<FederatedActivity>> ClaimPendingAsync(int batchSize, int perHostConcurrency, CancellationToken cancellationToken = default);

    /// <summary>Delivers one claimed activity, recording the outcome. True when the server accepted it.</summary>
    Task<bool> DeliverClaimedAsync(FederatedActivity activity, CancellationToken cancellationToken = default);
}
