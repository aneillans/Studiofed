using System.Text.Json;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// What this server tells a remote follower's: that their Follow was accepted or rejected, or that they were removed.
/// Every answer is saved together with what it answers, so neither exists without the other. Followers here are sent
/// nothing: their follow is just a row.
/// </summary>
public static class FollowAnswers
{
    /// <summary>
    /// Approves or rejects a request and queues the answer. Null if there's no such request, or it isn't
    /// <paramref name="localUserId"/>'s (null for anyone's).
    /// </summary>
    public static Task<FollowRequest?> DecideAsync(
        this IFollowRequestRepository requests, IActivityPubService activityPub, IActivityRepository activities, HttpRequest httpRequest,
        Guid id, Guid? localUserId, bool approve, string? reason = null, CancellationToken cancellationToken = default)
        => requests.DecideAsync(id, localUserId, approve, reason,
            (follow, changed) => QueueAsync(activityPub, activities, httpRequest, follow, follow.LocalUser!, approve, changed, cancellationToken), cancellationToken);

    /// <summary>
    /// Queues the answer to the current Follow, to be saved with the caller's changes. A Follow is answered once with the
    /// same answer, unless the decision was <paramref name="changed"/> in between.
    /// </summary>
    public static async Task QueueAsync(
        IActivityPubService activityPub, IActivityRepository activities, HttpRequest httpRequest, FollowRequest follow, LocalUser user, bool accept, bool changed, CancellationToken cancellationToken)
    {
        var id = follow.ResponseActivityId(accept ? "accept" : "reject");
        if (follow.FollowerUserId is not null)
        {
            return;
        }

        if (await activities.HasOutboundAsync(id, cancellationToken))
        {
            if (!changed)
            {
                return;
            }

            id = $"{id}:{Guid.NewGuid():N}";
        }

        await QueueAsync(activities, follow, user, id, accept ? "Accept" : "Reject", accept
            ? activityPub.BuildAcceptFollowActivity(httpRequest, user, follow.RemoteActorId, follow.ActivityId)
            : activityPub.BuildRejectFollowActivity(httpRequest, user, follow.RemoteActorId, follow.ActivityId), cancellationToken);
    }

    /// <summary>
    /// Removes a follower and queues a Reject of their Follow, as Mastodon sends when one is removed. False if they
    /// don't follow the account.
    /// </summary>
    public static Task<bool> RemoveAsync(
        this IFollowRequestRepository requests, IActivityPubService activityPub, IActivityRepository activities, HttpRequest httpRequest, FollowRequest follower, LocalUser user, CancellationToken cancellationToken = default)
        => requests.RemoveByRemoteActorAsync(follower.LocalUserId, follower.RemoteActorId, follow => follow.FollowerUserId is not null
            ? Task.CompletedTask
            : QueueAsync(activities, follow, user, follow.ResponseActivityId("remove"), "Reject",
                activityPub.BuildRejectFollowActivity(httpRequest, user, follow.RemoteActorId, follow.ActivityId), cancellationToken), cancellationToken);

    private static async Task QueueAsync(IActivityRepository activities, FollowRequest follow, LocalUser user, string id, string type, object payload, CancellationToken cancellationToken)
    {
        // An earlier answer that hasn't gone out doesn't any more.
        await activities.CancelWaitingAsync(follow.ObjectKey(), cancellationToken: cancellationToken);
        activities.QueueOutbound(new FederatedActivity
        {
            ActivityId = id,
            Username = user.Username,
            Type = type,
            PayloadJson = JsonSerializer.Serialize(payload),
            Direction = ActivityDirection.Outbound,
            DestinationInbox = follow.RemoteInbox,
            ObjectKey = follow.ObjectKey()
        });
    }
}
