using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed class PostgresActivityRepository(AppDbContext dbContext) : IActivityRepository
{
    // What can still be cancelled: not what takes something back (Delete, Undo).
    private static readonly string[] Cancellable = ["Create", "Update", "Announce", "Like", "Follow", "Accept", "Reject"];

    public void QueueInbound(FederatedActivity activity)
    {
        activity.Direction = ActivityDirection.Inbound;
        dbContext.FederatedActivities.Add(activity);
    }

    public Task<bool> HasInboundAsync(string activityId, CancellationToken cancellationToken = default)
        => dbContext.FederatedActivities.AnyAsync(x => x.ActivityId == activityId && x.Direction == ActivityDirection.Inbound, cancellationToken);

    public Task SaveAsync(CancellationToken cancellationToken = default) => dbContext.SaveChangesAsync(cancellationToken);

    public void Discard() => dbContext.ChangeTracker.Clear();

    public async Task<FederatedActivity> AddOutboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
    {
        activity.Direction = ActivityDirection.Outbound;
        dbContext.FederatedActivities.Add(activity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return activity;
    }

    public void QueueOutbound(FederatedActivity activity)
    {
        activity.Direction = ActivityDirection.Outbound;
        dbContext.FederatedActivities.Add(activity);
    }

    public async Task<IReadOnlyList<string>> ListWaitingInboxesAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        return await dbContext.FederatedActivities
            .Where(x => x.ObjectKey == objectKey
                && x.Direction == ActivityDirection.Outbound
                && x.DestinationInbox != null
                && Cancellable.Contains(x.Type)
                && (x.DeliveryStatus == "pending" || x.DeliveryStatus.StartsWith("failed:") || x.ClaimedUntilUtc >= now))
            .Select(x => x.DestinationInbox!)
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    public async Task CancelWaitingAsync(string objectKey, IReadOnlyCollection<string>? inboxes = null, CancellationToken cancellationToken = default)
    {
        var waiting = await dbContext.FederatedActivities
            .Where(x => x.ObjectKey == objectKey
                && x.Direction == ActivityDirection.Outbound
                && Cancellable.Contains(x.Type)
                && (inboxes == null || inboxes.Contains(x.DestinationInbox!))
                && (x.DeliveryStatus == "pending" || x.DeliveryStatus.StartsWith("failed:")))
            .ToListAsync(cancellationToken);
        foreach (var row in waiting)
        {
            // A worker's hold is left alone: what comes after waits for it.
            row.DeliveryStatus = DeliveryStates.Cancelled;
            row.NextRetryUtc = null;
        }
    }

    public async Task CompleteFanoutAsync(Guid jobId, IReadOnlyList<FederatedActivity> deliveries, CancellationToken cancellationToken = default)
    {
        try
        {
            foreach (var delivery in deliveries)
            {
                QueueOutbound(delivery);
            }

            // Saves the deliveries too.
            await MarkDeliveredAsync(jobId, true, "fanout-enqueued", cancellationToken);
        }
        catch
        {
            // Or recording the failure would try to save them again.
            dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    public Task<bool> HasOutboundAsync(string activityId, CancellationToken cancellationToken = default)
        => dbContext.FederatedActivities.AnyAsync(x => x.ActivityId == activityId && x.Direction == ActivityDirection.Outbound, cancellationToken);

    public async Task<bool> RemoveOutboundAsync(string activityId, CancellationToken cancellationToken = default)
    {
        var stored = await dbContext.FederatedActivities
            .FirstOrDefaultAsync(x => x.ActivityId == activityId && x.Direction == ActivityDirection.Outbound, cancellationToken);
        if (stored is null)
        {
            return false;
        }

        dbContext.FederatedActivities.Remove(stored);
        return true;
    }

    public Task<FederatedActivity?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => dbContext.FederatedActivities.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<IReadOnlyList<FederatedActivity>> ListOutboxAsync(string username, int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.FederatedActivities
            .AsNoTracking()
            .Where(x => x.Direction == ActivityDirection.Outbound
                && x.Username == username
                && x.DestinationInbox == null
                && x.Type != "ProfileUpdateFanout")
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FederatedActivity>> ListPendingOutboundAsync(int limit, CancellationToken cancellationToken = default)
    {
        // A pending row with NextRetryUtc set waits until then (a scheduled retry, or a delivery spread out on purpose).
        var now = DateTimeOffset.UtcNow;
        return await dbContext.FederatedActivities
            .Where(x => x.Direction == ActivityDirection.Outbound
                && x.DeliveryStatus == "pending"
                && (x.NextRetryUtc == null || x.NextRetryUtc <= now)
                && (x.DestinationInbox != null || x.Type == "ProfileUpdateFanout"))
            .OrderBy(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FederatedActivity>> ClaimOutboundAsync(int limit, TimeSpan lease, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var until = now + lease;
        if (dbContext.Database.IsNpgsql())
        {
            // One statement: rows another worker is taking right now are skipped rather than waited for, and the
            // ones taken here are marked before anyone else can see them as free.
            const int outbound = (int)ActivityDirection.Outbound;
            return await dbContext.FederatedActivities.FromSql($"""
                UPDATE "FederatedActivities" SET "ClaimedUntilUtc" = {until}
                WHERE "Id" IN (
                    SELECT "Id" FROM "FederatedActivities" due
                    WHERE "Direction" = {outbound}
                      AND ("ClaimedUntilUtc" IS NULL OR "ClaimedUntilUtc" < {now})
                      AND ("DestinationInbox" IS NOT NULL OR "Type" = 'ProfileUpdateFanout')
                      AND (("DeliveryStatus" = 'pending' AND ("NextRetryUtc" IS NULL OR "NextRetryUtc" <= {now}))
                        OR ("DeliveryStatus" LIKE 'failed:%' AND "DeliveryAttempts" < 5 AND "NextRetryUtc" <= {now}))
                      -- Not while an earlier one about the same object is still to go to the same inbox, or going.
                      -- The digest matches the index: an inbox can be too long to index as it is.
                      AND (due."ObjectKey" IS NULL OR NOT EXISTS (
                        SELECT 1 FROM "FederatedActivities" earlier
                        WHERE earlier."ObjectKey" = due."ObjectKey"
                          AND md5(earlier."DestinationInbox") = md5(due."DestinationInbox")
                          AND earlier."Direction" = {outbound}
                          AND (earlier."CreatedUtc", earlier."Id") < (due."CreatedUtc", due."Id")
                          AND (earlier."DeliveryStatus" = 'pending'
                            OR (earlier."DeliveryStatus" LIKE 'failed:%' AND earlier."DeliveryAttempts" < 5)
                            OR earlier."ClaimedUntilUtc" >= {now})))
                    ORDER BY COALESCE("NextRetryUtc", "CreatedUtc")
                    LIMIT {limit}
                    FOR UPDATE SKIP LOCKED)
                RETURNING *
                """).AsNoTracking().ToListAsync(cancellationToken);
        }

        // Other providers (tests): the same selection, held through the change tracker.
        var due = await dbContext.FederatedActivities
            .Where(x => x.Direction == ActivityDirection.Outbound
                && (x.ClaimedUntilUtc == null || x.ClaimedUntilUtc < now)
                && (x.DestinationInbox != null || x.Type == "ProfileUpdateFanout")
                && ((x.DeliveryStatus == "pending" && (x.NextRetryUtc == null || x.NextRetryUtc <= now))
                    || (x.DeliveryStatus.StartsWith("failed:") && x.DeliveryAttempts < 5 && x.NextRetryUtc <= now)))
            .Where(x => x.ObjectKey == null || !dbContext.FederatedActivities.Any(e => e.ObjectKey == x.ObjectKey
                && e.DestinationInbox == x.DestinationInbox
                && e.Direction == ActivityDirection.Outbound
                && e.CreatedUtc < x.CreatedUtc
                && (e.DeliveryStatus == "pending" || (e.DeliveryStatus.StartsWith("failed:") && e.DeliveryAttempts < 5) || e.ClaimedUntilUtc >= now)))
            .OrderBy(x => x.NextRetryUtc ?? x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
        foreach (var row in due)
        {
            row.ClaimedUntilUtc = until;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return due;
    }

    public async Task<IReadOnlyList<FederatedActivity>> ListRecentAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.FederatedActivities
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task MarkDeliveredAsync(Guid id, bool success, string? statusMessage, CancellationToken cancellationToken = default)
    {
        // Locked, so one cancelled at this moment stays cancelled.
        await using var transaction = dbContext.Database.IsNpgsql() && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var row = dbContext.Database.IsNpgsql()
            ? (await dbContext.FederatedActivities.FromSql($"""SELECT * FROM "FederatedActivities" WHERE "Id" = {id} FOR UPDATE""").ToListAsync(cancellationToken)).FirstOrDefault()
            : await dbContext.FederatedActivities.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null)
        {
            return;
        }

        row.DeliveryAttempts += 1;
        row.ClaimedUntilUtc = null;
        if (success)
        {
            row.DeliveryStatus = "delivered";
            row.DeliveredUtc = DateTimeOffset.UtcNow;
            row.NextRetryUtc = null;
        }
        else if (row.DeliveryStatus != DeliveryStates.Cancelled)
        {
            row.DeliveryStatus = $"failed:{statusMessage ?? "unknown"}";
            // Schedule retry using exponential backoff: 30s, 5m, 1h, 6h, 24h
            row.NextRetryUtc = CalculateNextRetry(row.DeliveryAttempts);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<FederatedActivity>> ListReadyForRetryAsync(int limit, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        return await dbContext.FederatedActivities
            .Where(x => x.Direction == ActivityDirection.Outbound
                && x.DeliveryStatus.StartsWith("failed:")
                && x.DeliveryAttempts < 5
                && x.NextRetryUtc <= now
                && (x.DestinationInbox != null || x.Type == "ProfileUpdateFanout"))
            .OrderBy(x => x.NextRetryUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task ScheduleRetryAsync(Guid id, int attemptNumber, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.FederatedActivities.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null)
        {
            return;
        }

        row.DeliveryStatus = "pending";
        row.ClaimedUntilUtc = null;
        row.NextRetryUtc = CalculateNextRetry(attemptNumber);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkAsDeadLetterAsync(Guid id, string reason, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.FederatedActivities.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null)
        {
            return;
        }

        row.DeliveryStatus = $"dead_letter:{reason}";
        row.ClaimedUntilUtc = null;
        row.NextRetryUtc = null;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> RequeueDeadLetterAsync(Guid id, bool resetAttempts = false, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.FederatedActivities.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null || !row.DeliveryStatus.StartsWith("dead_letter:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        row.DeliveryStatus = "pending";
        row.NextRetryUtc = DateTimeOffset.UtcNow;
        row.DeliveredUtc = null;
        if (resetAttempts)
        {
            row.DeliveryAttempts = 0;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static DateTimeOffset CalculateNextRetry(int attemptNumber)
    {
        // Exponential backoff: 30s, 5m, 1h, 6h, 24h
        var delays = new[] { 30, 300, 3600, 21600, 86400 };
        var delaySeconds = delays.Length > attemptNumber ? delays[attemptNumber - 1] : delays[^1];
        return DateTimeOffset.UtcNow.AddSeconds(delaySeconds);
    }
}

