using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed class PostgresDeliveryRepository(AppDbContext dbContext) : IDeliveryRepository
{
    public async Task<DeliveryLog> LogDeliveryAttemptAsync(
        Guid federatedActivityId,
        int attemptNumber,
        string destinationInbox,
        bool success,
        int? httpStatusCode = null,
        string? errorMessage = null,
        long? responseTimeMs = null,
        CancellationToken cancellationToken = default)
    {
        var log = new DeliveryLog
        {
            FederatedActivityId = federatedActivityId,
            AttemptNumber = attemptNumber,
            DestinationInbox = destinationInbox,
            Success = success,
            HttpStatusCode = httpStatusCode,
            ErrorMessage = errorMessage,
            ResponseTimeMs = responseTimeMs,
            AttemptedUtc = DateTimeOffset.UtcNow
        };

        dbContext.DeliveryLogs.Add(log);
        await dbContext.SaveChangesAsync(cancellationToken);
        return log;
    }

    public async Task<IReadOnlyList<DeliveryLog>> ListFailedDeliveriesAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.DeliveryLogs
            .AsNoTracking()
            .Where(x => !x.Success)
            .OrderByDescending(x => x.AttemptedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<(int totalAttempts, int successCount, double avgResponseTimeMs)> GetDeliveryMetricsAsync(
        string? destinationInbox = null,
        CancellationToken cancellationToken = default)
    {
        IQueryable<DeliveryLog> query = dbContext.DeliveryLogs.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(destinationInbox))
        {
            query = query.Where(x => x.DestinationInbox == destinationInbox);
        }

        var totalAttempts = await query.CountAsync(cancellationToken);
        var successCount = await query.Where(x => x.Success).CountAsync(cancellationToken);
        var avgResponseTime = await query
            .Where(x => x.ResponseTimeMs.HasValue)
            .AverageAsync(x => (double?)x.ResponseTimeMs, cancellationToken) ?? 0;

        return (totalAttempts, successCount, avgResponseTime);
    }
}

