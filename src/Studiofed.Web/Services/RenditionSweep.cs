using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// Removes renditions that no longer match their post's watermark after an account changes its watermark settings
/// (<see cref="LocalUser.RenditionSweepRequestedUtc"/>), and queues the new ones. Stale renditions cost storage and
/// are never served again, so every one is deleted, whatever watermark it was made for.
/// </summary>
public sealed class RenditionSweep(AppDbContext db, IMediaStorage storage, IRenditionQueue queue, PublicUrls urls, ILogger<RenditionSweep> logger)
{
    private const int PostsPerPage = 100;

    /// <summary>Sweeps up to <paramref name="maxAccounts"/> accounts that asked for it. Returns how many it finished.</summary>
    public async Task<int> RunAsync(int maxAccounts = 5, CancellationToken cancellationToken = default)
    {
        var due = await db.LocalUsers
            .Where(x => x.RenditionSweepRequestedUtc != null)
            .OrderBy(x => x.RenditionSweepRequestedUtc)
            .Take(Math.Max(1, maxAccounts))
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        foreach (var user in due)
        {
            await SweepAsync(user, cancellationToken);
        }

        return due.Count;
    }

    private async Task SweepAsync(LocalUser user, CancellationToken cancellationToken)
    {
        var requested = user.RenditionSweepRequestedUtc;
        var domain = urls.ConfiguredHandleDomain ?? user.RenditionSweepDomain;
        if (domain is null && user.WatermarkHandle)
        {
            // Without a configured public URL the handle's domain comes from requests; this request didn't record
            // one (only the startup sweep of older data does that). Nothing to compare against, so leave it be.
            logger.LogWarning("Skipping the rendition sweep for {Username}: no handle domain is known. Set Federation:PublicBaseUrl.", user.Username);
            await ClearAsync(user.Id, requested, cancellationToken);
            return;
        }

        var deleted = 0;
        Guid? after = null;
        while (true)
        {
            var page = await db.ImagePosts
                .Where(x => x.OwnerId == user.Id && (after == null || x.Id.CompareTo(after.Value) > 0))
                .OrderBy(x => x.Id)
                .Take(PostsPerPage)
                .Include(x => x.Media)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            if (page.Count == 0)
            {
                break;
            }

            foreach (var post in page)
            {
                var watermark = Watermarks.For(post, user, domain ?? string.Empty);
                foreach (var image in post.Media)
                {
                    deleted += await MediaRenditionService.RemoveStaleAsync(storage, image.ObjectKey, watermark, cancellationToken: cancellationToken);
                    // Ready before anyone asks; if the queue is full they're made on first view instead.
                    queue.TryQueue(image.ObjectKey, watermark, image.Animated);
                }
            }

            after = page[^1].Id;
        }

        await ClearAsync(user.Id, requested, cancellationToken);
        if (deleted > 0)
        {
            logger.LogInformation("Removed {Count} stale renditions of {Username}'s images", deleted, user.Username);
        }
    }

    // Only if nothing changed meanwhile: a newer request means another pass.
    private async Task ClearAsync(Guid userId, DateTimeOffset? requested, CancellationToken cancellationToken)
    {
        if (db.Database.IsRelational())
        {
            await db.LocalUsers
                .Where(x => x.Id == userId && x.RenditionSweepRequestedUtc == requested)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RenditionSweepRequestedUtc, (DateTimeOffset?)null).SetProperty(x => x.RenditionSweepDomain, (string?)null), cancellationToken);
            return;
        }

        var user = await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is not null && user.RenditionSweepRequestedUtc == requested)
        {
            user.RenditionSweepRequestedUtc = null;
            user.RenditionSweepDomain = null;
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}

/// <summary>Runs <see cref="RenditionSweep"/> every 30 seconds, on one replica at a time.</summary>
public sealed class RenditionSweepService(IServiceScopeFactory scopeFactory, IClusterLock clusterLock, ILogger<RenditionSweepService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using var held = await clusterLock.TryAcquireAsync("rendition-sweep", stoppingToken);
                if (held is null)
                {
                    continue;
                }

                using var scope = scopeFactory.CreateScope();
                var sweep = scope.ServiceProvider.GetRequiredService<RenditionSweep>();
                while (await sweep.RunAsync(cancellationToken: stoppingToken) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Storage or the database isn't reachable: the request stays and the next tick tries again.
                logger.LogError(ex, "Rendition sweep failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
