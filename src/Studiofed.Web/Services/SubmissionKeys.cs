using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// Lets a request that makes a post or comment be repeated safely, with an Idempotency-Key header as in Mastodon's API.
/// Each key belongs to an account and is saved together with what it made, so the unique index decides between two
/// requests that run at once.
/// </summary>
public sealed class SubmissionKeys(AppDbContext db)
{
    public const string Header = "Idempotency-Key";

    /// <summary>Sent as "true" when the answer is what an earlier request with the same key made.</summary>
    public const string ReplayedHeader = "Idempotency-Replayed";

    public const string TooLong = "Idempotency-Key must be at most 255 characters.";

    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(1);

    /// <summary>The request's key, null without one; or why it's refused.</summary>
    public static (string? Key, string? Error) Read(HttpRequest request)
    {
        var key = request.Headers[Header].ToString().Trim();
        return key.Length > SubmissionKey.MaxLength ? (null, TooLong) : (key.Length == 0 ? null : key, null);
    }

    /// <summary>What <paramref name="userId"/> already made with this key, or null.</summary>
    public async Task<Guid?> FindAsync(Guid userId, string? key, CancellationToken cancellationToken = default)
        => key is null
            ? null
            : await db.SubmissionKeys.Where(x => x.LocalUserId == userId && x.Key == key).Select(x => (Guid?)x.ItemId).FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Runs <paramref name="create"/>, which calls what it's given with the new item's id just before it saves the item.
    /// When another request with the same key saved first, nothing is made and <c>Earlier</c> is what that one made. That
    /// shows as a duplicate key, or as a concurrency failure when both used up the same rows.
    /// </summary>
    public async Task<(T? Created, Guid? Earlier)> RunAsync<T>(Guid userId, string? key, Func<Action<Guid>?, Task<T>> create) where T : class
    {
        if (key is null)
        {
            return (await create(null), null);
        }

        try
        {
            return (await create(id => db.SubmissionKeys.Add(new SubmissionKey { LocalUserId = userId, Key = key, ItemId = id })), null);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.IsDuplicate())
        {
            // What wasn't saved would otherwise be tried again by the next save.
            db.ChangeTracker.Clear();
            if (await FindAsync(userId, key, CancellationToken.None) is { } earlier)
            {
                return (null, earlier);
            }

            throw;
        }
    }

    /// <summary>Removes keys past their <see cref="Lifetime"/>. Returns how many.</summary>
    public async Task<int> RemoveExpiredAsync(CancellationToken cancellationToken = default)
    {
        var before = DateTimeOffset.UtcNow - Lifetime;
        var expired = await db.SubmissionKeys.IgnoreQueryFilters().Where(x => x.CreatedUtc <= before).ToListAsync(cancellationToken);
        db.SubmissionKeys.RemoveRange(expired);
        await db.SaveChangesAsync(cancellationToken);
        return expired.Count;
    }
}

/// <summary>Removes expired submission keys, hourly, on one replica.</summary>
public sealed class SubmissionKeyCleanupService(IServiceScopeFactory scopeFactory, IClusterLock clusterLock, ILogger<SubmissionKeyCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await using var held = await clusterLock.TryAcquireAsync("submission-key-cleanup", stoppingToken);
                if (held is null)
                {
                    continue;
                }

                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<SubmissionKeys>().RemoveExpiredAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Submission key cleanup failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
