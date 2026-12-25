using Microsoft.Extensions.Options;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>
/// Sends queued activities: takes a batch, delivers it in parallel within the Federation:Delivery* limits, and goes
/// straight on to the next batch while there's anything due. Once the queue is empty it waits DeliveryIdleSeconds.
/// </summary>
public sealed class FederationDeliveryBackgroundService(
    IServiceProvider serviceProvider,
    FederationWorkerStatus status,
    IOptions<FederationOptions> options,
    ILogger<FederationDeliveryBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var settings = options.Value;
            var backlog = false;
            try
            {
                IReadOnlyList<FederatedActivity> claimed;
                using (var scope = serviceProvider.CreateScope())
                {
                    claimed = await scope.ServiceProvider.GetRequiredService<IFederationDeliveryService>()
                        .ClaimPendingAsync(settings.DeliveryBatchSize, settings.DeliveryPerHostConcurrency, stoppingToken);
                }

                var delivered = await DeliverAllAsync(claimed, settings.DeliveryConcurrency, settings.DeliveryPerHostConcurrency, DeliverOneAsync, stoppingToken);
                status.RecordRun(delivered);
                if (delivered > 0)
                {
                    logger.LogInformation("Delivered {DeliveredCount} federated activities.", delivered);
                }

                // Fewer than a batch can also mean that one server has more waiting than its share.
                backlog = claimed.Count > 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                status.RecordError(ex);
                logger.LogError(ex, "Federation delivery worker failed.");
            }

            if (!backlog)
            {
                await Task.Delay(TimeSpan.FromSeconds(settings.DeliveryIdleSeconds), stoppingToken);
            }
        }
    }

    // Each delivery has its own scope: the repositories share a DbContext, which can't be used by two at once.
    private async Task<bool> DeliverOneAsync(FederatedActivity activity, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = serviceProvider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IFederationDeliveryService>().DeliverClaimedAsync(activity, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Left claimed, it's picked up again when the lease runs out.
            logger.LogError(ex, "Delivering activity {ActivityId} to {Inbox} failed.", activity.ActivityId, activity.DestinationInbox);
            return false;
        }
    }

    /// <summary>
    /// Delivers <paramref name="activities"/>, at most <paramref name="concurrency"/> at once and
    /// <paramref name="perHost"/> to any one server. Deliveries to the same inbox go one at a time, in the order given,
    /// so a Create reaches a server before the Update or Delete that follows it. Answers how many were accepted.
    /// </summary>
    public static async Task<int> DeliverAllAsync(
        IReadOnlyList<FederatedActivity> activities,
        int concurrency,
        int perHost,
        Func<FederatedActivity, CancellationToken, Task<bool>> deliver,
        CancellationToken cancellationToken)
    {
        if (activities.Count == 0)
        {
            return 0;
        }

        using var all = new SemaphoreSlim(concurrency);
        var hosts = activities.Select(HostOf).Distinct().ToDictionary(h => h, _ => new SemaphoreSlim(perHost));
        var delivered = 0;
        try
        {
            await Task.WhenAll(activities
                .GroupBy(a => a.DestinationInbox ?? string.Empty)
                .Select(async inbox =>
                {
                    foreach (var activity in inbox)
                    {
                        var host = hosts[HostOf(activity)];
                        await host.WaitAsync(cancellationToken);
                        try
                        {
                            await all.WaitAsync(cancellationToken);
                            try
                            {
                                if (await deliver(activity, cancellationToken))
                                {
                                    Interlocked.Increment(ref delivered);
                                }
                            }
                            finally
                            {
                                all.Release();
                            }
                        }
                        finally
                        {
                            host.Release();
                        }
                    }
                }));
        }
        finally
        {
            foreach (var host in hosts.Values)
            {
                host.Dispose();
            }
        }

        return delivered;
    }

    private static string HostOf(FederatedActivity activity)
        => Uri.TryCreate(activity.DestinationInbox, UriKind.Absolute, out var inbox) ? inbox.Authority.ToLowerInvariant() : string.Empty;
}
