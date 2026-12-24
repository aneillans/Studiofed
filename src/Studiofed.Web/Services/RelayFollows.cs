using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

/// <summary>
/// Subscriptions to Mastodon-style relays, which only pass on a server's posts once it follows them: the instance
/// actor sends a Follow of the Public collection to the relay's inbox, and the relay's Accept turns the subscription
/// on. Posts then go to the relay while relay participation is on (see <see cref="RelayService"/>).
/// </summary>
public interface IRelayFollows
{
    /// <summary>Records a pending subscription and queues the Follow. Throws <see cref="ArgumentException"/> for an unusable inbox.</summary>
    Task<RelaySubscription> SubscribeAsync(HttpRequest request, string inbox, CancellationToken cancellationToken = default);

    /// <summary>Removes a subscription, telling the relay with an Undo when we followed it. False when there's no such subscription.</summary>
    Task<bool> UnsubscribeAsync(HttpRequest request, Guid id, CancellationToken cancellationToken = default);

    /// <summary>Applies a relay's Accept or Reject of our Follow. Anything else is ignored.</summary>
    Task HandleResponseAsync(JsonElement activity, CancellationToken cancellationToken = default);

    /// <summary>Every subscription, pending or not, newest first.</summary>
    Task<IReadOnlyList<RelaySubscription>> ListAsync(int limit, CancellationToken cancellationToken = default);
}

public sealed class RelayFollows(AppDbContext db, IActivityRepository activities, PublicUrls urls, IOptions<FederationOptions> options) : IRelayFollows
{
    public async Task<RelaySubscription> SubscribeAsync(HttpRequest request, string inbox, CancellationToken cancellationToken = default)
    {
        inbox = inbox.Trim();
        var allowHttp = options.Value.AllowLocalNetwork;
        if (inbox.Length > 2048
            || !Uri.TryCreate(inbox, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (allowHttp && uri.Scheme == Uri.UriSchemeHttp))
            || urls.IsLocalHost(uri.Authority, request) || urls.IsLocalHost(uri.Host, request))
        {
            throw new ArgumentException("The relay inbox must be an https URL on another server, such as https://relay.example/inbox.");
        }

        var known = await db.RelaySubscriptions.Where(x => x.RelayInbox == inbox).ToListAsync(cancellationToken);
        if (known.FirstOrDefault(x => x.FollowActivityId is not null) is { } existing)
        {
            return existing;
        }

        // One that only followed us becomes a subscription like any other, once it accepts our Follow.
        var follow = known.FirstOrDefault();
        if (follow is null)
        {
            // The inbox stands in for the relay's actor until its Accept says who it is.
            follow = new RelaySubscription { RelayActorId = inbox, RelayInbox = inbox };
            db.RelaySubscriptions.Add(follow);
        }

        var actorUrl = urls.Absolute(request, "/actor");
        follow.Approved = false;
        follow.FollowActivityId = $"{actorUrl}#relay-follows/{Guid.NewGuid():N}";
        activities.QueueOutbound(new FederatedActivity
        {
            ActivityId = follow.FollowActivityId,
            Username = InstanceActor.ActivityUsername,
            Type = "Follow",
            PayloadJson = JsonSerializer.Serialize(FollowOf(follow.FollowActivityId, actorUrl)),
            Direction = ActivityDirection.Outbound,
            DestinationInbox = inbox,
            ObjectKey = KeyOf(inbox)
        });
        await db.SaveChangesAsync(cancellationToken);
        return follow;
    }

    public async Task<bool> UnsubscribeAsync(HttpRequest request, Guid id, CancellationToken cancellationToken = default)
    {
        var subscription = await db.RelaySubscriptions.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (subscription is null)
        {
            return false;
        }

        db.RelaySubscriptions.Remove(subscription);
        if (subscription.FollowActivityId is { } followId)
        {
            var actorUrl = urls.Absolute(request, "/actor");
            await activities.CancelWaitingAsync(KeyOf(subscription.RelayInbox), cancellationToken: cancellationToken);
            activities.QueueOutbound(new FederatedActivity
            {
                ActivityId = $"{followId}/undo",
                Username = InstanceActor.ActivityUsername,
                Type = "Undo",
                PayloadJson = JsonSerializer.Serialize(ActivityPubJson.Document(new
                {
                    id = $"{followId}/undo",
                    type = "Undo",
                    actor = actorUrl,
                    @object = new { id = followId, type = "Follow", actor = actorUrl, @object = ActivityPubJson.PublicAudience }
                })),
                Direction = ActivityDirection.Outbound,
                DestinationInbox = subscription.RelayInbox,
                ObjectKey = KeyOf(subscription.RelayInbox)
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task HandleResponseAsync(JsonElement activity, CancellationToken cancellationToken = default)
    {
        var type = InboundChecks.Text(activity, "type");
        var actor = InboundChecks.IdOf(activity, "actor");
        var followId = InboundChecks.IdOf(activity, "object");
        if (type is not ("Accept" or "Reject") || actor is null || followId is null)
        {
            return;
        }

        // Only the relay's own server answers for it.
        var pending = await db.RelaySubscriptions.FirstOrDefaultAsync(x => x.FollowActivityId == followId, cancellationToken);
        if (pending is null || !InboundChecks.SameOrigin(actor, pending.RelayInbox))
        {
            return;
        }

        if (type == "Reject")
        {
            db.RelaySubscriptions.Remove(pending);
        }
        else if (await db.RelaySubscriptions.FirstOrDefaultAsync(x => x.RelayActorId == actor && x.Id != pending.Id, cancellationToken) is { } known)
        {
            // Known already, by another inbox: one subscription, at the inbox the admin gave.
            known.FollowActivityId = pending.FollowActivityId;
            known.RelayInbox = pending.RelayInbox;
            known.Approved = true;
            db.RelaySubscriptions.Remove(pending);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }
        else
        {
            pending.RelayActorId = actor;
            pending.Approved = true;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<RelaySubscription>> ListAsync(int limit, CancellationToken cancellationToken = default)
        => await db.RelaySubscriptions.AsNoTracking().OrderByDescending(x => x.CreatedUtc).Take(Math.Clamp(limit, 1, 1000)).ToListAsync(cancellationToken);

    // A relay's Follow and Undo are delivered in order. Inboxes can be longer than a key.
    public static string KeyOf(string inbox)
        => $"relay-follow:{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(inbox)))[..32]}";

    private static object FollowOf(string followId, string actorUrl) => ActivityPubJson.Document(new
    {
        id = followId,
        type = "Follow",
        actor = actorUrl,
        @object = ActivityPubJson.PublicAudience
    });
}
