using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IActivityRepository
{
    /// <summary>
    /// Records an activity that arrived, without saving it: it's saved with what it does, so one that failed isn't
    /// recorded.
    /// </summary>
    void QueueInbound(FederatedActivity activity);

    /// <summary>Whether an activity that arrived is recorded. The default (for test doubles) says no.</summary>
    Task<bool> HasInboundAsync(string activityId, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Saves what's queued, if anything still is. The default (for test doubles) does nothing.</summary>
    Task SaveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Forgets every unsaved change, after a save that failed. The default (for test doubles) does nothing.</summary>
    void Discard()
    {
    }

    Task<FederatedActivity> AddOutboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Queues an outbound activity without saving it: the next save of anything else in the scope stores both or
    /// neither. The default (for test doubles) adds it at once.
    /// </summary>
    void QueueOutbound(FederatedActivity activity) => AddOutboundAsync(activity).GetAwaiter().GetResult();

    /// <summary>
    /// Cancels what's still to be delivered with this <see cref="FederatedActivity.ObjectKey"/>, to <paramref name="inboxes"/>
    /// or to everyone, with the next save: Creates, Updates, Announces, Likes, Follows and the answers to
    /// them, but not what takes something back. One a worker is sending now isn't tried again if it fails. Dead letters and
    /// those an administrator cancelled can't be put back in the queue after it. The default (for test doubles) does nothing.
    /// </summary>
    Task CancelWaitingAsync(string objectKey, IReadOnlyCollection<string>? inboxes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// The inboxes something with this <see cref="FederatedActivity.ObjectKey"/> is still on its way to, of the kinds
    /// <see cref="CancelWaitingAsync"/> cancels. What changes or takes back an object goes to them too, after it: a
    /// server's inbox can change in between, and it may have received something that's recorded as failed. The default
    /// (for test doubles) knows of none.
    /// </summary>
    Task<IReadOnlyList<string>> ListWaitingInboxesAsync(string objectKey, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Puts the content an object has now in what's still to be delivered with this <see cref="FederatedActivity.ObjectKey"/>,
    /// with the next save: <paramref name="create"/> in each Create and <paramref name="update"/> in the latest Update to an
    /// inbox, the others being cancelled. When each is next tried stays the same, but it gets all its attempts again, as
    /// something new. One a worker holds goes out as it was, and has the new content if it's tried again. Call it in the
    /// transaction the save is in. Gives the inboxes with such an Update, which need no other. The default (for
    /// test doubles) finds none.
    /// </summary>
    Task<IReadOnlySet<string>> RefreshWaitingAsync(string objectKey, string create, string update, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

    /// <summary>
    /// The inboxes a <c>Create</c> or <c>Update</c> with this <see cref="FederatedActivity.ObjectKey"/> has gone to, or may
    /// have (a server that didn't answer can have received it), apart from those a later <c>Delete</c> reached and those on
    /// suspended servers. The default (for test doubles) knows of none.
    /// </summary>
    Task<IReadOnlyList<string>> ListSentInboxesAsync(string objectKey, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Whether another server has been sent it at any time, whatever followed, or is about to be. The default (for test
    /// doubles) says no.
    /// </summary>
    Task<bool> WasSentAsync(string objectKey, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>
    /// A claimed activity as it's stored just before it's sent: an edit can have given it new content, or a refreshed actor
    /// a new address, since it was claimed. Null when it's not to be sent: it has been cancelled, and is released, or the claim
    /// isn't this worker's any more. The default (for test doubles) gives it back as it is.
    /// </summary>
    Task<FederatedActivity?> StillToSendAsync(FederatedActivity claimed, CancellationToken cancellationToken = default) => Task.FromResult<FederatedActivity?>(claimed);

    /// <summary>Stores the deliveries a fanout job expands into and marks the job done, all or none of it.</summary>
    async Task CompleteFanoutAsync(Guid jobId, IReadOnlyList<FederatedActivity> deliveries, CancellationToken cancellationToken = default)
    {
        foreach (var delivery in deliveries)
        {
            await AddOutboundAsync(delivery, cancellationToken);
        }

        await MarkDeliveredAsync(jobId, true, "fanout-enqueued", cancellationToken);
    }

    /// <summary>Whether an outbound activity with this ActivityId is already stored. The default (for test doubles) says no.</summary>
    Task<bool> HasOutboundAsync(string activityId, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Removes an outbound activity by its ActivityId, such as a post's outbox entry, with the next save. False if there was none.</summary>
    Task<bool> RemoveOutboundAsync(string activityId, CancellationToken cancellationToken = default);
    Task<FederatedActivity?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FederatedActivity>> ListOutboxAsync(string username, int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FederatedActivity>> ListPendingOutboundAsync(int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FederatedActivity>> ListRecentAsync(int limit, CancellationToken cancellationToken = default);
    Task MarkDeliveredAsync(Guid id, bool success, string? statusMessage, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FederatedActivity>> ListReadyForRetryAsync(int limit, CancellationToken cancellationToken = default);
    Task ScheduleRetryAsync(Guid id, int attemptNumber, CancellationToken cancellationToken = default);
    Task MarkAsDeadLetterAsync(Guid id, string reason, CancellationToken cancellationToken = default);

    /// <summary>Puts a dead letter back in the queue. False if it isn't one, or must not be sent any more (<see cref="Requeueing"/>).</summary>
    Task<bool> RequeueDeadLetterAsync(Guid id, bool resetAttempts = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes up to <paramref name="limit"/> outbound activities that are due (new, or failed and due a retry) and not
    /// held by another worker, and holds them for <paramref name="lease"/>. Recording the attempt releases them.
    /// The default (for test doubles) lists without holding; the Postgres repository holds them, so any number of
    /// replicas can deliver at once without sending anything twice.
    /// </summary>
    async Task<IReadOnlyList<FederatedActivity>> ClaimOutboundAsync(int limit, TimeSpan lease, CancellationToken cancellationToken = default)
        => [.. await ListPendingOutboundAsync(limit, cancellationToken), .. await ListReadyForRetryAsync(limit, cancellationToken)];
}

