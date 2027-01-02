using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

/// <summary>Where an outbound delivery stands, derived from <see cref="FederatedActivity.DeliveryStatus"/>.</summary>
public enum DeliveryState
{
    Queued,
    Retrying,
    DeadLetter,
    Delivered,
    Cancelled
}

public static class DeliveryStates
{
    /// <summary>
    /// Cancelled because what it's about was changed, taken back or deleted, so it must not be sent any more. Those an
    /// administrator cancelled before <see cref="CancelledByAdmin"/> was added have it too.
    /// </summary>
    public const string Withdrawn = "cancelled";

    /// <summary>Cancelled by an administrator, who can put it back.</summary>
    public const string CancelledByAdmin = "cancelled:admin";

    // Statuses are "pending", "delivered", "cancelled", "cancelled:admin", "failed:<reason>" and "dead_letter:<reason>".
    public static DeliveryState Of(string status) => status switch
    {
        "delivered" => DeliveryState.Delivered,
        Withdrawn or CancelledByAdmin => DeliveryState.Cancelled,
        _ when status.StartsWith("failed:", StringComparison.Ordinal) => DeliveryState.Retrying,
        _ when status.StartsWith("dead_letter:", StringComparison.Ordinal) => DeliveryState.DeadLetter,
        _ => DeliveryState.Queued
    };

    /// <summary>The reason after the colon in failed and dead-letter statuses.</summary>
    public static string? Detail(string status)
    {
        var colon = status.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? null : status[(colon + 1)..];
    }

    public static bool TryParse(string? value, out DeliveryState? state)
    {
        state = null;
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "" or "all": return true;
            case "queued": state = DeliveryState.Queued; return true;
            case "retrying": state = DeliveryState.Retrying; return true;
            case "deadletter" or "dead_letter" or "dead-letter": state = DeliveryState.DeadLetter; return true;
            case "delivered": state = DeliveryState.Delivered; return true;
            case "cancelled": state = DeliveryState.Cancelled; return true;
            default: return false;
        }
    }
}

public sealed record FederationSummary(
    int Queued,
    int Retrying,
    int DeadLetter,
    int Cancelled,
    int DeliveredSince,
    int InboundSince,
    DateTimeOffset? OldestWaitingUtc,
    int AttemptsSince,
    int SuccessesSince,
    double AverageResponseMs);

/// <summary>Deliveries by state. <see cref="Total"/> includes cancelled ones.</summary>
public sealed record QueueCounts(int Total, int Pending, int Failed, int DeadLetter, int Delivered);

public sealed record DestinationHealth(
    string Host,
    int Attempts,
    int Successes,
    int Waiting,
    DateTimeOffset? LastSuccessUtc,
    DateTimeOffset? LastFailureUtc,
    string? LastError);

/// <summary>Read and repair access to the federation delivery queue for administrators.</summary>
public interface IFederationMonitor
{
    Task<FederationSummary> GetSummaryAsync(DateTimeOffset since, CancellationToken cancellationToken = default);

    /// <summary>Every delivery by state, and the profile update fanout jobs among them.</summary>
    Task<(QueueCounts All, QueueCounts Fanout)> CountQueueAsync(CancellationToken cancellationToken = default);

    /// <summary>Outbound deliveries, newest first. A null state means all of them.</summary>
    Task<IReadOnlyList<FederatedActivity>> ListOutboundAsync(DeliveryState? state, string? type, int limit, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FederatedActivity>> ListInboundAsync(string? type, int limit, CancellationToken cancellationToken = default);
    Task<FederatedActivity?> FindAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DeliveryLog>> ListAttemptsAsync(Guid activityId, CancellationToken cancellationToken = default);

    /// <summary>Delivery results per remote server since <paramref name="since"/>, plus what is still waiting for each.</summary>
    Task<IReadOnlyList<DestinationHealth>> ListDestinationsAsync(DateTimeOffset since, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a retrying delivery now, or puts a dead-letter or cancelled one back in the queue with its attempts reset,
    /// unless it must not be sent any more (<see cref="Requeueing"/>). Null when that's done, otherwise why it isn't.
    /// </summary>
    Task<string?> RetryNowAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Why <see cref="RetryNowAsync"/> would refuse a dead-letter or cancelled delivery; null if it wouldn't.</summary>
    Task<string?> WhyNotRequeueAsync(FederatedActivity activity, CancellationToken cancellationToken = default);

    /// <summary>Stops a delivery that hasn't succeeded from being attempted again.</summary>
    Task<bool> CancelAsync(Guid id, CancellationToken cancellationToken = default);
}

public sealed class PostgresFederationMonitor(AppDbContext dbContext) : IFederationMonitor
{
    public const string FanoutType = "ProfileUpdateFanout";

    // Outbound rows that are deliveries. A post's outbox entry (outbound, no destination) is never delivered and is
    // not part of the queue; profile-update fanout jobs have no destination but are worked by the delivery service.
    private IQueryable<FederatedActivity> Deliveries()
        => dbContext.FederatedActivities.Where(x => x.Direction == ActivityDirection.Outbound
            && (x.DestinationInbox != null || x.Type == FanoutType));

    private static IQueryable<FederatedActivity> InState(IQueryable<FederatedActivity> query, DeliveryState state) => state switch
    {
        DeliveryState.Queued => query.Where(x => x.DeliveryStatus == "pending"),
        DeliveryState.Retrying => query.Where(x => x.DeliveryStatus.StartsWith("failed:")),
        DeliveryState.DeadLetter => query.Where(x => x.DeliveryStatus.StartsWith("dead_letter:")),
        DeliveryState.Delivered => query.Where(x => x.DeliveryStatus == "delivered"),
        _ => query.Where(x => x.DeliveryStatus == DeliveryStates.Withdrawn || x.DeliveryStatus == DeliveryStates.CancelledByAdmin)
    };

    private IQueryable<FederatedActivity> Waiting()
        => Deliveries().Where(x => x.DeliveryStatus == "pending" || x.DeliveryStatus.StartsWith("failed:"));

    public async Task<FederationSummary> GetSummaryAsync(DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        var deliveries = Deliveries().AsNoTracking();
        var attempts = dbContext.DeliveryLogs.AsNoTracking().Where(x => x.AttemptedUtc >= since);

        return new FederationSummary(
            Queued: await InState(deliveries, DeliveryState.Queued).CountAsync(cancellationToken),
            Retrying: await InState(deliveries, DeliveryState.Retrying).CountAsync(cancellationToken),
            DeadLetter: await InState(deliveries, DeliveryState.DeadLetter).CountAsync(cancellationToken),
            Cancelled: await InState(deliveries, DeliveryState.Cancelled).CountAsync(cancellationToken),
            // Only activities sent to another server: a finished fanout job sends nothing itself.
            DeliveredSince: await InState(deliveries, DeliveryState.Delivered).CountAsync(x => x.DeliveredUtc >= since && x.DestinationInbox != null, cancellationToken),
            InboundSince: await dbContext.FederatedActivities.CountAsync(x => x.Direction == ActivityDirection.Inbound && x.CreatedUtc >= since, cancellationToken),
            OldestWaitingUtc: await Waiting().MinAsync(x => (DateTimeOffset?)x.CreatedUtc, cancellationToken),
            AttemptsSince: await attempts.CountAsync(cancellationToken),
            SuccessesSince: await attempts.CountAsync(x => x.Success, cancellationToken),
            AverageResponseMs: await attempts.Where(x => x.ResponseTimeMs != null).AverageAsync(x => (double?)x.ResponseTimeMs, cancellationToken) ?? 0);
    }

    public async Task<(QueueCounts All, QueueCounts Fanout)> CountQueueAsync(CancellationToken cancellationToken = default)
    {
        var counts = await Deliveries().AsNoTracking()
            .GroupBy(x => x.Type == FanoutType)
            .Select(g => new
            {
                Fanout = g.Key,
                Total = g.Count(),
                Pending = g.Count(x => x.DeliveryStatus == "pending"),
#pragma warning disable CA1310 // Becomes SQL, which has no comparison to choose.
                Failed = g.Count(x => x.DeliveryStatus.StartsWith("failed:")),
                DeadLetter = g.Count(x => x.DeliveryStatus.StartsWith("dead_letter:")),
#pragma warning restore CA1310
                Delivered = g.Count(x => x.DeliveryStatus == "delivered")
            })
            .ToListAsync(cancellationToken);
        QueueCounts Sum(bool onlyFanout)
        {
            var rows = counts.Where(x => x.Fanout || !onlyFanout).ToList();
            return new QueueCounts(rows.Sum(x => x.Total), rows.Sum(x => x.Pending), rows.Sum(x => x.Failed), rows.Sum(x => x.DeadLetter), rows.Sum(x => x.Delivered));
        }

        return (Sum(onlyFanout: false), Sum(onlyFanout: true));
    }

    public async Task<IReadOnlyList<FederatedActivity>> ListOutboundAsync(DeliveryState? state, string? type, int limit, CancellationToken cancellationToken = default)
    {
        var query = Deliveries().AsNoTracking();
        if (state is { } value)
        {
            query = InState(query, value);
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            query = query.Where(x => x.Type == type);
        }

        return await query.OrderByDescending(x => x.CreatedUtc).Take(limit).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FederatedActivity>> ListInboundAsync(string? type, int limit, CancellationToken cancellationToken = default)
    {
        var query = dbContext.FederatedActivities.AsNoTracking().Where(x => x.Direction == ActivityDirection.Inbound);
        if (!string.IsNullOrWhiteSpace(type))
        {
            query = query.Where(x => x.Type == type);
        }

        return await query.OrderByDescending(x => x.CreatedUtc).Take(limit).ToListAsync(cancellationToken);
    }

    public Task<FederatedActivity?> FindAsync(Guid id, CancellationToken cancellationToken = default)
        => dbContext.FederatedActivities.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<IReadOnlyList<DeliveryLog>> ListAttemptsAsync(Guid activityId, CancellationToken cancellationToken = default)
        => await dbContext.DeliveryLogs
            .AsNoTracking()
            .Where(x => x.FederatedActivityId == activityId)
            .OrderBy(x => x.AttemptedUtc)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DestinationHealth>> ListDestinationsAsync(DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        var perInbox = await dbContext.DeliveryLogs
            .AsNoTracking()
            .Where(x => x.AttemptedUtc >= since)
            .GroupBy(x => x.DestinationInbox)
            .Select(g => new
            {
                Inbox = g.Key,
                Attempts = g.Count(),
                Successes = g.Count(x => x.Success),
                LastSuccess = g.Where(x => x.Success).Max(x => (DateTimeOffset?)x.AttemptedUtc),
                LastFailure = g.Where(x => !x.Success).Max(x => (DateTimeOffset?)x.AttemptedUtc)
            })
            .ToListAsync(cancellationToken);

        var waiting = await Waiting()
            .AsNoTracking()
            .Where(x => x.DestinationInbox != null)
            .GroupBy(x => x.DestinationInbox!)
            .Select(g => new { Inbox = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var recentFailures = await dbContext.DeliveryLogs
            .AsNoTracking()
            .Where(x => !x.Success && x.AttemptedUtc >= since)
            .OrderByDescending(x => x.AttemptedUtc)
            .Take(500)
            .Select(x => new { x.DestinationInbox, x.HttpStatusCode, x.ErrorMessage })
            .ToListAsync(cancellationToken);

        var lastErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var failure in recentFailures)
        {
            var error = failure.ErrorMessage ?? (failure.HttpStatusCode is { } code ? $"HTTP {code}" : "Unknown error");
            lastErrors.TryAdd(HostOf(failure.DestinationInbox), error);
        }

        var hosts = perInbox.Select(x => HostOf(x.Inbox)).Concat(waiting.Select(x => HostOf(x.Inbox))).Distinct(StringComparer.OrdinalIgnoreCase);
        return hosts
            .Select(host =>
            {
                var results = perInbox.Where(x => string.Equals(HostOf(x.Inbox), host, StringComparison.OrdinalIgnoreCase)).ToList();
                return new DestinationHealth(
                    host,
                    results.Sum(x => x.Attempts),
                    results.Sum(x => x.Successes),
                    waiting.Where(x => string.Equals(HostOf(x.Inbox), host, StringComparison.OrdinalIgnoreCase)).Sum(x => x.Count),
                    results.Max(x => x.LastSuccess),
                    results.Max(x => x.LastFailure),
                    lastErrors.GetValueOrDefault(host));
            })
            .OrderByDescending(x => x.Waiting)
            .ThenByDescending(x => x.Attempts - x.Successes)
            .ThenBy(x => x.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<string?> RetryNowAsync(Guid id, CancellationToken cancellationToken = default)
    {
        const string wrongState = "Only retrying, dead-letter or cancelled deliveries can be retried.";
        if (!await Deliveries().AnyAsync(x => x.Id == id, cancellationToken))
        {
            return wrongState;
        }

        await using var transaction = await Requeueing.BeginAsync(dbContext, cancellationToken);
        var row = await Requeueing.HoldAsync(dbContext, id, cancellationToken);
        switch (row is null ? (DeliveryState?)null : DeliveryStates.Of(row.DeliveryStatus))
        {
            case DeliveryState.Retrying:
                row!.NextRetryUtc = DateTimeOffset.UtcNow;
                break;
            case DeliveryState.DeadLetter or DeliveryState.Cancelled:
                if (await WhyNotRequeueAsync(row!, cancellationToken) is { } refusal)
                {
                    return refusal;
                }

                row!.DeliveryStatus = "pending";
                row.DeliveryAttempts = 0;
                row.NextRetryUtc = DateTimeOffset.UtcNow;
                break;
            default:
                return wrongState;
        }

        // Whoever does this thinks the server is back, so it isn't held to its past.
        await ServerFailures.ForgetAsync(dbContext, row!.DestinationInbox, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return null;
    }

    public Task<string?> WhyNotRequeueAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
        => Requeueing.WhyNotAsync(dbContext, activity, cancellationToken);

    public async Task<bool> CancelAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var row = await Deliveries().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null || DeliveryStates.Of(row.DeliveryStatus) is DeliveryState.Delivered or DeliveryState.Cancelled)
        {
            return false;
        }

        row.DeliveryStatus = DeliveryStates.CancelledByAdmin;
        row.NextRetryUtc = null;
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public static string HostOf(string? inbox)
        => Uri.TryCreate(inbox, UriKind.Absolute, out var uri) ? uri.Authority : inbox ?? string.Empty;
}

/// <summary>What the delivery worker last did, for the admin page. Held in memory, so it resets on restart.</summary>
public sealed class FederationWorkerStatus
{
    private readonly Lock _gate = new();
    private DateTimeOffset? _lastRunUtc;
    private int _lastRunDelivered;
    private DateTimeOffset? _lastErrorUtc;
    private string? _lastError;

    public void RecordRun(int delivered)
    {
        lock (_gate)
        {
            _lastRunUtc = DateTimeOffset.UtcNow;
            _lastRunDelivered = delivered;
        }
    }

    public void RecordError(Exception exception)
    {
        lock (_gate)
        {
            _lastErrorUtc = DateTimeOffset.UtcNow;
            _lastError = $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    public (DateTimeOffset? LastRunUtc, int LastRunDelivered, DateTimeOffset? LastErrorUtc, string? LastError) Snapshot()
    {
        lock (_gate)
        {
            return (_lastRunUtc, _lastRunDelivered, _lastErrorUtc, _lastError);
        }
    }
}
