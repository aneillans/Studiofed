using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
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

    /// <summary>
    /// Ends every follow these accounts elsewhere have of anyone here, and drops their requests, as Mastodon does when it
    /// suspends them: they're still active on their own server, which passes them our posts for as long as it thinks they
    /// follow. Each follow gets a Reject. Saved with the caller's changes; on Postgres the caller has a transaction open,
    /// so no request is approved in between. Returns how many follows ended.
    /// </summary>
    public static async Task<int> EndAllAsync(AppDbContext db, IActivityPubService activityPub, HttpRequest httpRequest, IReadOnlyCollection<string> actorUris, CancellationToken cancellationToken)
    {
        // Those of suspended accounts here too: they'd be back with the account. Only what's locked is read, as one stored
        // since could still be answered or taken back before the caller's save.
        var uris = actorUris.ToArray();
        var ids = db.Database.IsNpgsql()
            ? await db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "FollowRequests" WHERE "FollowerUserId" IS NULL AND "RemoteActorId" = ANY({uris}) ORDER BY "Id" FOR UPDATE""").ToListAsync(cancellationToken)
            : await db.FollowRequests.IgnoreQueryFilters().Where(x => x.FollowerUserId == null && uris.Contains(x.RemoteActorId)).Select(x => x.Id).ToListAsync(cancellationToken);
        var follows = await db.FollowRequests.IgnoreQueryFilters().Include(x => x.LocalUser)
            .Where(x => ids.Contains(x.Id))
            .ToListAsync(cancellationToken);
        var approved = follows.Where(x => x.Approved && !x.Rejected).ToList();
        var activities = new PostgresActivityRepository(db);
        foreach (var follow in approved.Where(x => x.LocalUser is not null && !string.IsNullOrWhiteSpace(x.RemoteInbox)))
        {
            await QueueAsync(activities, follow, follow.LocalUser!, follow.ResponseActivityId("reject-suspended"), "Reject",
                activityPub.BuildRejectFollowActivity(httpRequest, follow.LocalUser!, follow.RemoteActorId, follow.ActivityId), cancellationToken);
        }

        db.FollowRequests.RemoveRange(follows);
        return approved.Count;
    }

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
            ObjectKey = follow.ObjectKey(),
            RecipientActorId = follow.RemoteActorId
        });
    }
}
