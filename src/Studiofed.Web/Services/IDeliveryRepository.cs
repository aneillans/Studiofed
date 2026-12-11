using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IDeliveryRepository
{
    Task<DeliveryLog> LogDeliveryAttemptAsync(
        Guid federatedActivityId,
        int attemptNumber,
        string destinationInbox,
        bool success,
        int? httpStatusCode = null,
        string? errorMessage = null,
        long? responseTimeMs = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DeliveryLog>> ListFailedDeliveriesAsync(int limit, CancellationToken cancellationToken = default);

    Task<(int totalAttempts, int successCount, double avgResponseTimeMs)> GetDeliveryMetricsAsync(
        string? destinationInbox = null,
        CancellationToken cancellationToken = default);
}

