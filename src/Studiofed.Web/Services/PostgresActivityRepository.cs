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
                && (x.DeliveryStatus == "pending" || x.DeliveryStatus.StartsWith("failed:")
                    // Nor may an administrator put these back.
                    || x.DeliveryStatus.StartsWith("dead_letter:") || x.DeliveryStatus == DeliveryStates.CancelledByAdmin))
            .ToListAsync(cancellationToken);
        foreach (var row in waiting)
        {
            // A worker's hold is left alone: what comes after waits for it.
            row.DeliveryStatus = DeliveryStates.Withdrawn;
            row.NextRetryUtc = null;
        }
    }

    public async Task<IReadOnlySet<string>> RefreshWaitingAsync(string objectKey, string create, string update, CancellationToken cancellationToken = default)
    {
        // Locked until the caller's save, so no worker takes one with the old content now.
        var now = DateTimeOffset.UtcNow;
        var waiting = dbContext.Database.IsNpgsql()
            ? await dbContext.FederatedActivities.FromSql($"""
                SELECT * FROM "FederatedActivities"
                WHERE "ObjectKey" = {objectKey} AND "Direction" = {(int)ActivityDirection.Outbound} AND "DestinationInbox" IS NOT NULL
                  AND "Type" IN ('Create', 'Update')
                  AND ("DeliveryStatus" IN ('pending', {DeliveryStates.CancelledByAdmin}) OR "DeliveryStatus" LIKE 'failed:%' OR "DeliveryStatus" LIKE 'dead_letter:%')
                ORDER BY "Id" FOR UPDATE
                """).ToListAsync(cancellationToken)
            : await dbContext.FederatedActivities
                .Where(x => x.ObjectKey == objectKey && x.Direction == ActivityDirection.Outbound && x.DestinationInbox != null
                    && (x.Type == "Create" || x.Type == "Update")
                    && (x.DeliveryStatus == "pending" || x.DeliveryStatus == DeliveryStates.CancelledByAdmin || x.DeliveryStatus.StartsWith("failed:") || x.DeliveryStatus.StartsWith("dead_letter:")))
                .ToListAsync(cancellationToken);

        // Those that have stopped stay so, but are sent as the post is now if an administrator puts them back.
        foreach (var row in waiting.Where(x => DeliveryStates.Of(x.DeliveryStatus) is DeliveryState.DeadLetter or DeliveryState.Cancelled).ToList())
        {
            row.PayloadJson = row.Type == "Create" ? create : update;
            waiting.Remove(row);
        }

        // One a worker has taken may be going out as it was, so it doesn't count as refreshed. If that fails, it's tried
        // again as the post is now.
        foreach (var row in waiting.Where(x => x.ClaimedUntilUtc >= now).ToList())
        {
            row.PayloadJson = row.Type == "Create" ? create : update;
            waiting.Remove(row);
        }

        foreach (var row in waiting.Where(x => x.Type == "Create"))
        {
            (row.PayloadJson, row.DeliveryAttempts) = (create, 0);
        }

        var updated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in waiting.Where(x => x.Type == "Update").OrderByDescending(x => x.CreatedUtc))
        {
            if (updated.Add(row.DestinationInbox!))
            {
                (row.PayloadJson, row.DeliveryAttempts) = (update, 0);
            }
            else
            {
                (row.DeliveryStatus, row.NextRetryUtc) = (DeliveryStates.Withdrawn, null);
            }
        }

        return updated;
    }

    public async Task<IReadOnlyList<string>> ListSentInboxesAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        var rows = await dbContext.FederatedActivities.AsNoTracking()
            .Where(x => x.ObjectKey == objectKey && x.Direction == ActivityDirection.Outbound && x.DestinationInbox != null
                // Any attempt may have arrived. The log is asked, as an edit or a requeue sets the count back. One that's
                // been claimed, however long ago, may be on its way or have been when its worker stopped.
                && (((x.Type == "Create" || x.Type == "Update") && (x.DeliveryStatus == "delivered" || x.ClaimedUntilUtc != null || x.DeliveryLogs.Any()))
                    || (x.Type == "Delete" && x.DeliveryStatus == "delivered")))
            .Select(x => new { Inbox = x.DestinationInbox!, x.Type, x.CreatedUtc })
            .ToListAsync(cancellationToken);
        var inboxes = rows.GroupBy(x => x.Inbox, StringComparer.Ordinal)
            .Where(x => x.MaxBy(r => r.CreatedUtc)!.Type != "Delete")
            .Select(x => x.Key)
            .ToList();
        var (suspended, _) = await InboundChecks.RestrictedAsync(dbContext, inboxes, cancellationToken);
        return [.. inboxes.Where(x => !suspended.Contains(x))];
    }

    public Task<bool> WasSentAsync(string objectKey, CancellationToken cancellationToken = default)
        => dbContext.FederatedActivities.AnyAsync(x => x.ObjectKey == objectKey && x.Direction == ActivityDirection.Outbound && x.DestinationInbox != null
            // A Delete counts too: some servers refuse a post for good once they've had one, even if they never had the post.
            && (x.Type == "Delete"
                || ((x.Type == "Create" || x.Type == "Update")
                    && (x.DeliveryStatus == "delivered" || x.DeliveryStatus == "pending" || x.DeliveryStatus.StartsWith("failed:") || x.ClaimedUntilUtc != null || x.DeliveryLogs.Any()))), cancellationToken);

    public async Task<FederatedActivity?> StillToSendAsync(FederatedActivity claimed, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.FederatedActivities.AsNoTracking().FirstOrDefaultAsync(x => x.Id == claimed.Id, cancellationToken);
        if (row is null || row.ClaimedUntilUtc != claimed.ClaimedUntilUtc || row.ClaimedUntilUtc < DateTimeOffset.UtcNow)
        {
            return null;
        }

        if (DeliveryStates.Of(row.DeliveryStatus) != DeliveryState.Cancelled)
        {
            return row;
        }

        // Released, so that what follows it, such as a Delete, needn't wait for the lease to run out.
        await using var transaction = dbContext.Database.IsNpgsql() && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (await LockedAsync(claimed.Id, cancellationToken) is { } held && held.ClaimedUntilUtc == row.ClaimedUntilUtc)
        {
            held.ClaimedUntilUtc = null;
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return null;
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
        // One server's share of a batch, so one that doesn't answer can't take all of it and hold up the others.
        var share = Math.Max(1, limit / 5);
        if (dbContext.Database.IsNpgsql())
        {
            // One statement: rows another worker is taking right now are skipped rather than waited for, and the
            // ones taken here are marked before anyone else can see them as free. What can change meanwhile is checked
            // again on the rows being locked.
            const int outbound = (int)ActivityDirection.Outbound;
            return await dbContext.FederatedActivities.FromSql($"""
                UPDATE "FederatedActivities" SET "ClaimedUntilUtc" = {until}
                WHERE "Id" IN (
                    SELECT taken."Id" FROM "FederatedActivities" taken
                    JOIN (
                        SELECT "Id", COALESCE("NextRetryUtc", "CreatedUtc") AS at,
                          row_number() OVER (PARTITION BY split_part("DestinationInbox", '/', 3) ORDER BY COALESCE("NextRetryUtc", "CreatedUtc"), "Id") AS place
                        FROM "FederatedActivities" due
                        WHERE "Direction" = {outbound}
                          AND ("ClaimedUntilUtc" IS NULL OR "ClaimedUntilUtc" < {now})
                          AND ("DestinationInbox" IS NOT NULL OR "Type" = 'ProfileUpdateFanout')
                          AND (("DeliveryStatus" = 'pending' AND ("NextRetryUtc" IS NULL OR "NextRetryUtc" <= {now}))
                            OR ("DeliveryStatus" LIKE 'failed:%' AND "DeliveryAttempts" < {DeliveryRetries.MaxAttempts} AND "NextRetryUtc" <= {now}))
                          -- Not while an earlier one about the same object is still to go to the same inbox, or going.
                          -- The digest matches the index: an inbox can be too long to index as it is.
                          AND (due."ObjectKey" IS NULL OR NOT EXISTS (
                            SELECT 1 FROM "FederatedActivities" earlier
                            WHERE earlier."ObjectKey" = due."ObjectKey"
                              AND md5(earlier."DestinationInbox") = md5(due."DestinationInbox")
                              AND earlier."Direction" = {outbound}
                              AND (earlier."CreatedUtc", earlier."Id") < (due."CreatedUtc", due."Id")
                              AND (earlier."DeliveryStatus" = 'pending'
                                OR (earlier."DeliveryStatus" LIKE 'failed:%' AND earlier."DeliveryAttempts" < {DeliveryRetries.MaxAttempts})
                                OR earlier."ClaimedUntilUtc" >= {now})))
                    ) ranked ON ranked."Id" = taken."Id"
                    WHERE ranked.place <= {share}
                      AND (taken."ClaimedUntilUtc" IS NULL OR taken."ClaimedUntilUtc" < {now})
                      AND (taken."DeliveryStatus" = 'pending' OR taken."DeliveryStatus" LIKE 'failed:%')
                      AND (taken."NextRetryUtc" IS NULL OR taken."NextRetryUtc" <= {now})
                    ORDER BY ranked.at
                    LIMIT {limit}
                    FOR UPDATE OF taken SKIP LOCKED)
                RETURNING *
                """).AsNoTracking().ToListAsync(cancellationToken);
        }

        // Other providers (tests): the same selection, held through the change tracker.
        var ready = await dbContext.FederatedActivities
            .Where(x => x.Direction == ActivityDirection.Outbound
                && (x.ClaimedUntilUtc == null || x.ClaimedUntilUtc < now)
                && (x.DestinationInbox != null || x.Type == "ProfileUpdateFanout")
                && ((x.DeliveryStatus == "pending" && (x.NextRetryUtc == null || x.NextRetryUtc <= now))
                    || (x.DeliveryStatus.StartsWith("failed:") && x.DeliveryAttempts < DeliveryRetries.MaxAttempts && x.NextRetryUtc <= now)))
            .Where(x => x.ObjectKey == null || !dbContext.FederatedActivities.Any(e => e.ObjectKey == x.ObjectKey
                && e.DestinationInbox == x.DestinationInbox
                && e.Direction == ActivityDirection.Outbound
                && e.CreatedUtc < x.CreatedUtc
                && (e.DeliveryStatus == "pending" || (e.DeliveryStatus.StartsWith("failed:") && e.DeliveryAttempts < DeliveryRetries.MaxAttempts) || e.ClaimedUntilUtc >= now)))
            .OrderBy(x => x.NextRetryUtc ?? x.CreatedUtc)
            .ToListAsync(cancellationToken);
        var due = ready
            .GroupBy(x => PostgresFederationMonitor.HostOf(x.DestinationInbox))
            .SelectMany(x => x.Take(share))
            .OrderBy(x => x.NextRetryUtc ?? x.CreatedUtc)
            .Take(limit)
            .ToList();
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
        var row = await LockedAsync(id, cancellationToken);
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
        else if (DeliveryStates.Of(row.DeliveryStatus) != DeliveryState.Cancelled)
        {
            row.DeliveryStatus = $"failed:{statusMessage ?? "unknown"}";
            row.NextRetryUtc = DateTimeOffset.UtcNow + DeliveryRetries.DelayAfter(row.DeliveryAttempts);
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
                && x.DeliveryAttempts < DeliveryRetries.MaxAttempts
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
        row.NextRetryUtc = DateTimeOffset.UtcNow + DeliveryRetries.DelayAfter(attemptNumber);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkAsDeadLetterAsync(Guid id, string reason, CancellationToken cancellationToken = default)
    {
        // As above: one cancelled at this moment stays cancelled, so nobody retries it.
        await using var transaction = dbContext.Database.IsNpgsql() && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var row = await LockedAsync(id, cancellationToken);
        if (row is null)
        {
            return;
        }

        row.DeliveryStatus = DeliveryStates.Of(row.DeliveryStatus) == DeliveryState.Cancelled ? row.DeliveryStatus : $"dead_letter:{reason}";
        row.ClaimedUntilUtc = null;
        row.NextRetryUtc = null;
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }

    private async Task<FederatedActivity?> LockedAsync(Guid id, CancellationToken cancellationToken)
        => dbContext.Database.IsNpgsql()
            ? (await dbContext.FederatedActivities.FromSql($"""SELECT * FROM "FederatedActivities" WHERE "Id" = {id} FOR UPDATE""").ToListAsync(cancellationToken)).FirstOrDefault()
            : await dbContext.FederatedActivities.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<bool> RequeueDeadLetterAsync(Guid id, bool resetAttempts = false, CancellationToken cancellationToken = default)
    {
        await using var transaction = await Requeueing.BeginAsync(dbContext, cancellationToken);
        var row = await Requeueing.HoldAsync(dbContext, id, cancellationToken);
        if (row is null || !row.DeliveryStatus.StartsWith("dead_letter:", StringComparison.OrdinalIgnoreCase)
            || await Requeueing.WhyNotAsync(dbContext, row, cancellationToken) is not null)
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

        // Whoever does this thinks the server is back, so it isn't held to its past.
        await ServerFailures.ForgetAsync(dbContext, row.DestinationInbox, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return true;
    }
}

