using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>
/// Looks again for what was saved under an id or inbox a remote actor no longer has, by requests that had read it before
/// the move: a few minutes after it, and once more after an hour.
/// </summary>
public sealed class ReplacedActorIds(AppDbContext db, IOptions<FederationOptions> options, PublicUrls urls, ILogger<ReplacedActorIds> logger)
{
    /// <summary>How long after the move the first look is.</summary>
    public static readonly TimeSpan First = TimeSpan.FromMinutes(5);

    /// <summary>How long after the move the last one is.</summary>
    public static readonly TimeSpan Last = TimeSpan.FromHours(1);

    // One that keeps failing is given up after this.
    private static readonly TimeSpan GiveUp = TimeSpan.FromDays(1);

    /// <summary>Does the looks that are due. Returns how many.</summary>
    public async Task<int> RepeatDueAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var due = await db.ReplacedActorIds.AsNoTracking().Where(x => x.DueUtc <= now).OrderBy(x => x.DueUtc).ToListAsync(cancellationToken);
        var configured = urls.BaseUrl is { } baseUrl ? Accounts.RequestFor(baseUrl) : null;
        foreach (var replaced in due)
        {
            var next = replaced.ReplacedUtc + Last;
            var finished = now >= next;
            try
            {
                await RemoteActorIds.MoveLateAsync(db, replaced.OldUri, replaced.NewUri, new(replaced.OldInbox, replaced.OldSharedInbox, replaced.Except),
                    new ActivityPubService(options), configured, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Looking again for what was saved for {Old}, now {Actor}, failed", replaced.OldUri, replaced.NewUri);
                (finished, next) = (now >= replaced.ReplacedUtc + GiveUp, now + First);
            }

            // The actor can have been given yet another id meanwhile, and then there's more to look for.
            await using var own = RemoteActorIds.NewContext(db);
            if (await own.ReplacedActorIds.FirstOrDefaultAsync(x => x.OldUri == replaced.OldUri, cancellationToken) is not { } row
                || row.ReplacedUtc != replaced.ReplacedUtc || row.NewUri != replaced.NewUri)
            {
                continue;
            }

            if (finished)
            {
                own.ReplacedActorIds.Remove(row);
            }
            else
            {
                row.DueUtc = next;
            }

            await own.SaveChangesAsync(cancellationToken);
        }

        return due.Count;
    }
}

/// <summary>Does the looks of <see cref="ReplacedActorIds"/> that are due, every minute, on one replica.</summary>
public sealed class ReplacedActorIdService(IServiceScopeFactory scopeFactory, IClusterLock clusterLock, ILogger<ReplacedActorIdService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await using var held = await clusterLock.TryAcquireAsync("replaced-actor-ids", stoppingToken);
                if (held is null)
                {
                    continue;
                }

                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ReplacedActorIds>().RepeatDueAsync(DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Looking again for what was saved under replaced actor ids failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
