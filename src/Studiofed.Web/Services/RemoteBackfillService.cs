using Microsoft.Extensions.Options;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>
/// Fetches recent posts of newly followed remote accounts (<see cref="IRemotePosts.BackfillAsync"/>) in the
/// background. Which accounts are due is kept in the database, so nothing is lost across restarts.
/// </summary>
public sealed class RemoteBackfillService(
    IServiceScopeFactory scopeFactory,
    IClusterLock clusterLock,
    IOptions<FederationOptions> options,
    ILogger<RemoteBackfillService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PruneEvery = TimeSpan.FromHours(1);
    private DateTimeOffset _prunedUtc = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                // One replica at a time, so an account's outbox isn't fetched twice.
                await using var held = await clusterLock.TryAcquireAsync("remote-backfill", stoppingToken);
                if (held is null)
                {
                    continue;
                }

                using var scope = scopeFactory.CreateScope();
                var posts = scope.ServiceProvider.GetRequiredService<IRemotePosts>();
                while (await posts.BackfillAsync(cancellationToken: stoppingToken) > 0)
                {
                }

                // Relayed posts past Federation:RelayedPostRetentionDays, hourly.
                if (DateTimeOffset.UtcNow - _prunedUtc >= PruneEvery)
                {
                    _prunedUtc = DateTimeOffset.UtcNow;
                    var removed = await posts.PruneRelayedAsync(options.Value.RelayedPostRetentionDays, stoppingToken);
                    if (removed > 0)
                    {
                        logger.LogInformation("Removed {Count} relayed posts past retention", removed);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The database isn't reachable yet, or similar: try again on the next tick.
                logger.LogError(ex, "Fetching recent posts of followed accounts failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
