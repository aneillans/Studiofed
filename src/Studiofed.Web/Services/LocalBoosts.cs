using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

/// <summary>How many boosts a post has, and whether the viewer is one of them.</summary>
public readonly record struct BoostStats(int Count, bool BoostedByMe);

/// <summary>
/// A boost by someone here: of a post here (<see cref="Post"/>) or of a remote post (<see cref="RemotePost"/>).
/// <see cref="Id"/> is the boost's own row, which the Mastodon API gives as the reblog's id.
/// </summary>
public sealed record LocalBoost(LocalUser Booster, string ActivityId, DateTimeOffset BoostedUtc, ImagePost? Post, RemotePost? RemotePost, Guid Id = default)
{
    /// <summary>The boosted post's id, local or remote.</summary>
    public Guid PostId => Post?.Id ?? RemotePost!.Id;
}

/// <summary>
/// Boosts by people here (ActivityPub Announce, Mastodon's reblog), of posts here, their own included, and of posts
/// kept from other servers. A user boosts a post once; boosting again after an unboost sends a new Announce, which
/// puts the post back at the top of followers' feeds. Each Announce, and each unboost's Undo, goes to the booster's
/// followers elsewhere and, for a remote post, to its author's server. Only public and unlisted posts can be boosted:
/// the caller checks that.
/// </summary>
public interface ILocalBoosts
{
    /// <summary>Boosts a post here. <paramref name="post"/> needs its Owner loaded.</summary>
    Task<BoostStats> BoostAsync(HttpRequest request, AuthUser viewer, ImagePost post, CancellationToken cancellationToken = default);

    Task<BoostStats> UnboostAsync(HttpRequest request, AuthUser viewer, ImagePost post, CancellationToken cancellationToken = default);

    /// <summary>Boosts a remote post. <paramref name="post"/> needs its RemoteActor loaded.</summary>
    Task<BoostStats> BoostRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default);

    Task<BoostStats> UnboostRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default);

    /// <summary>
    /// Boosts by <paramref name="boosterIds"/>, newest first, of posts that can still be boosted (public or unlisted),
    /// leaving out blocked accounts and servers. Posts come with their author and images.
    /// </summary>
    Task<IReadOnlyList<LocalBoost>> ListAsync(IReadOnlyCollection<Guid> boosterIds, DateTimeOffset? before, int limit, CancellationToken cancellationToken = default);

    /// <summary>The boosts by the user called <paramref name="username"/>, as <see cref="ListAsync"/> lists them.</summary>
    Task<IReadOnlyList<LocalBoost>> ListForUserAsync(string username, DateTimeOffset? before, int limit, CancellationToken cancellationToken = default);

    /// <summary>The Announce that was sent for <paramref name="boost"/>, as the booster's outbox lists it.</summary>
    object AnnounceFor(HttpRequest request, LocalBoost boost);

    /// <summary>Stats for each local post: boosts from here and elsewhere.</summary>
    Task<IReadOnlyDictionary<Guid, BoostStats>> ForPostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default);

    /// <summary>Stats for each remote post: only boosts from people here are known.</summary>
    Task<IReadOnlyDictionary<Guid, BoostStats>> ForRemotePostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default);
}

public sealed class LocalBoosts(
    AppDbContext db,
    IActivityPubService activityPub,
    IActivityRepository activities,
    IFollowRequestRepository followRequests,
    PublicUrls urls) : ILocalBoosts
{
    public async Task<BoostStats> BoostAsync(HttpRequest request, AuthUser viewer, ImagePost post, CancellationToken cancellationToken = default)
    {
        if (!await db.AnnounceActivities.AnyAsync(x => x.PostId == post.Id && x.LocalUserId == viewer.Id, cancellationToken))
        {
            var boost = new AnnounceActivity { PostId = post.Id, LocalUserId = viewer.Id, ActivityId = NewActivityId(request, viewer) };
            db.AnnounceActivities.Add(boost);
            var announce = Announce(request, viewer, boost.ActivityId, urls.PostId(request, post), ActorUrl(request, post.Owner!.Username), post.Visibility == PostVisibility.Unlisted, boost.CreatedUtc);
            await QueueAsync(viewer, "Announce", boost.ActivityId, boost.ActivityId, announce, author: null, cancellationToken);

            // The boost and its activities are saved together. If a second click raced this one, neither is: that one's went.
            await SaveIgnoringDuplicateAsync(cancellationToken);
        }

        return await StatsAsync(post.Id, viewer.Id, cancellationToken);
    }

    public async Task<BoostStats> UnboostAsync(HttpRequest request, AuthUser viewer, ImagePost post, CancellationToken cancellationToken = default)
    {
        var boost = await db.AnnounceActivities.FirstOrDefaultAsync(x => x.PostId == post.Id && x.LocalUserId == viewer.Id, cancellationToken);
        if (boost is not null)
        {
            db.AnnounceActivities.Remove(boost);
            await activities.CancelWaitingAsync(boost.ActivityId, cancellationToken: cancellationToken);
            await QueueAsync(viewer, "Undo", boost.ActivityId, $"{boost.ActivityId}/undo", Undo(request, viewer, boost.ActivityId, urls.PostId(request, post)), author: null, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        return await StatsAsync(post.Id, viewer.Id, cancellationToken);
    }

    public async Task<BoostStats> BoostRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default)
    {
        if (!await db.RemotePostBoosts.AnyAsync(x => x.RemotePostId == post.Id && x.LocalUserId == viewer.Id, cancellationToken))
        {
            var boost = new RemotePostBoost { RemotePostId = post.Id, LocalUserId = viewer.Id, ActivityId = NewActivityId(request, viewer) };
            db.RemotePostBoosts.Add(boost);
            var announce = Announce(request, viewer, boost.ActivityId, post.Uri, post.RemoteActor!.Uri, post.Visibility == RemotePostVisibility.Unlisted, boost.CreatedUtc);
            await QueueAsync(viewer, "Announce", boost.ActivityId, boost.ActivityId, announce, post.RemoteActor, cancellationToken);
            await SaveIgnoringDuplicateAsync(cancellationToken);
        }

        return await RemoteStatsAsync(post.Id, viewer.Id, cancellationToken);
    }

    public async Task<BoostStats> UnboostRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default)
    {
        var boost = await db.RemotePostBoosts.FirstOrDefaultAsync(x => x.RemotePostId == post.Id && x.LocalUserId == viewer.Id, cancellationToken);
        if (boost is not null)
        {
            db.RemotePostBoosts.Remove(boost);
            await activities.CancelWaitingAsync(boost.ActivityId, cancellationToken: cancellationToken);
            await QueueAsync(viewer, "Undo", boost.ActivityId, $"{boost.ActivityId}/undo", Undo(request, viewer, boost.ActivityId, post.Uri), post.RemoteActor, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await RemotePosts.DropUnkeptAsync(db, [post.Id], cancellationToken);
        }

        return await RemoteStatsAsync(post.Id, viewer.Id, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, BoostStats>> ForPostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default)
    {
        if (postIds.Count == 0)
        {
            return new Dictionary<Guid, BoostStats>();
        }

        var counts = await db.AnnounceActivities
            .Where(x => postIds.Contains(x.PostId))
            .GroupBy(x => x.PostId)
            .Select(g => new { PostId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.PostId, x => x.Count, cancellationToken);
        var mine = viewerId is { } viewer
            ? await db.AnnounceActivities.Where(x => postIds.Contains(x.PostId) && x.LocalUserId == viewer).Select(x => x.PostId).ToListAsync(cancellationToken)
            : [];

        return postIds.Distinct().ToDictionary(id => id, id => new BoostStats(counts.GetValueOrDefault(id), mine.Contains(id)));
    }

    public async Task<IReadOnlyDictionary<Guid, BoostStats>> ForRemotePostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default)
    {
        if (postIds.Count == 0)
        {
            return new Dictionary<Guid, BoostStats>();
        }

        var counts = await db.RemotePostBoosts
            .Where(x => postIds.Contains(x.RemotePostId))
            .GroupBy(x => x.RemotePostId)
            .Select(g => new { PostId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.PostId, x => x.Count, cancellationToken);
        var mine = viewerId is { } viewer
            ? await db.RemotePostBoosts.Where(x => postIds.Contains(x.RemotePostId) && x.LocalUserId == viewer).Select(x => x.RemotePostId).ToListAsync(cancellationToken)
            : [];

        return postIds.Distinct().ToDictionary(id => id, id => new BoostStats(counts.GetValueOrDefault(id), mine.Contains(id)));
    }

    public async Task<IReadOnlyList<LocalBoost>> ListAsync(IReadOnlyCollection<Guid> boosterIds, DateTimeOffset? before, int limit, CancellationToken cancellationToken = default)
    {
        if (boosterIds.Count == 0)
        {
            return [];
        }

        var local = db.AnnounceActivities
            .AsNoTracking()
            .Include(x => x.LocalUser)
            .Include(x => x.Post!).ThenInclude(p => p.Owner)
            .Include(x => x.Post!).ThenInclude(p => p.Media.OrderBy(m => m.Position))
            .Where(x => x.LocalUserId != null && boosterIds.Contains(x.LocalUserId.Value))
            .Where(x => x.Post != null && (x.Post.Visibility == PostVisibility.Public || x.Post.Visibility == PostVisibility.Unlisted));
        var remote = db.RemotePostBoosts
            .AsNoTracking()
            .Include(x => x.LocalUser)
            .Include(x => x.RemotePost!).ThenInclude(p => p.RemoteActor)
            .Include(x => x.RemotePost!).ThenInclude(p => p.Media.OrderBy(m => m.Position))
            .Where(x => boosterIds.Contains(x.LocalUserId))
            .Where(x => x.RemotePost!.Visibility != RemotePostVisibility.FollowersOnly)
            // As in ApiRemotePostsController.VisibleTo: nothing to show until its media could be checked.
            .Where(x => x.RemotePost!.MediaCheckUtc == null || x.RemotePost.Media.Any(m => m.Kind == RemoteMediaKind.Image || m.Kind == RemoteMediaKind.Gif))
            .Where(x => !db.BlockedDomains.Any(b => b.Severity == DomainBlockSeverity.Suspend && (x.RemotePost!.RemoteActor!.Domain.ToLower() == b.Domain.ToLower() || x.RemotePost!.RemoteActor!.Domain.ToLower().EndsWith("." + b.Domain.ToLower()))))
            .Where(x => !db.BlockedUsers.Any(b => b.RemoteActorId == x.RemotePost!.RemoteActor!.Uri && !b.ShadowSilence));
        if (before is { } cursor)
        {
            local = local.Where(x => x.CreatedUtc < cursor);
            remote = remote.Where(x => x.CreatedUtc < cursor);
        }

        var localBoosts = await local.OrderByDescending(x => x.CreatedUtc).Take(limit).ToListAsync(cancellationToken);
        var remoteBoosts = await remote.OrderByDescending(x => x.CreatedUtc).Take(limit).ToListAsync(cancellationToken);
        await DomainBlocks.HideRejectedMediaAsync(db, remoteBoosts.Select(x => x.RemotePost), cancellationToken);
        await CustomEmojis.AttachAsync(
            db,
            [.. localBoosts.Select(x => x.LocalUser), .. localBoosts.Select(x => x.Post), .. remoteBoosts.Select(x => x.LocalUser), .. remoteBoosts.Select(x => x.RemotePost)],
            cancellationToken);

        return localBoosts.Select(x => new LocalBoost(x.LocalUser!, x.ActivityId, x.CreatedUtc, x.Post, null, x.Id))
            .Concat(remoteBoosts.Select(x => new LocalBoost(x.LocalUser!, x.ActivityId, x.CreatedUtc, null, x.RemotePost, x.Id)))
            .OrderByDescending(x => x.BoostedUtc)
            .Take(limit)
            .ToList();
    }

    public async Task<IReadOnlyList<LocalBoost>> ListForUserAsync(string username, DateTimeOffset? before, int limit, CancellationToken cancellationToken = default)
    {
        var userId = await db.LocalUsers.Where(x => x.Username.ToLower() == username.ToLower()).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
        return userId is { } id ? await ListAsync([id], before, limit, cancellationToken) : [];
    }

    public object AnnounceFor(HttpRequest request, LocalBoost boost)
        => boost.Post is { } post
            ? activityPub.BuildAnnounceActivity(request, boost.Booster.Username, boost.ActivityId, urls.PostId(request, post), ActorUrl(request, post.Owner!.Username), post.Visibility == PostVisibility.Unlisted, boost.BoostedUtc)
            : activityPub.BuildAnnounceActivity(request, boost.Booster.Username, boost.ActivityId, boost.RemotePost!.Uri, boost.RemotePost.RemoteActor!.Uri, boost.RemotePost.Visibility == RemotePostVisibility.Unlisted, boost.BoostedUtc);

    private object Announce(HttpRequest request, AuthUser viewer, string activityId, string objectUri, string authorUri, bool unlisted, DateTimeOffset published)
        => activityPub.BuildAnnounceActivity(request, viewer.Username, activityId, objectUri, authorUri, unlisted, published);

    // Undo embeds the Announce it takes back, as Mastodon sends it.
    private object Undo(HttpRequest request, AuthUser viewer, string announceId, string objectUri)
        => activityPub.BuildUndoActivity(request, viewer.Username, new
        {
            id = announceId,
            type = "Announce",
            actor = ActorUrl(request, viewer.Username),
            @object = objectUri
        });

    // One delivery to each server followers are on, and to the remote author's inbox when there is one. Saved with the
    // boost they're about; an Undo waits for an Announce that's being sent.
    private async Task QueueAsync(AuthUser viewer, string type, string boostId, string activityId, object activity, RemoteActor? author, CancellationToken cancellationToken)
    {
        var followers = await followRequests.ListFollowerInboxesAsync([viewer.Id], cancellationToken);
        var inboxes = followers.Select(x => x.Destination).ToHashSet(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(author?.Inbox) && followers.All(x => x.Inbox != author.Inbox))
        {
            inboxes.Add(author.Inbox);
        }

        if (type == "Undo")
        {
            inboxes.UnionWith(await activities.ListWaitingInboxesAsync(boostId, cancellationToken));
        }

        var payload = JsonSerializer.Serialize(activity);
        var recipients = author is null ? [] : Recipients.Of([(author.Uri, author.Inbox)], followers);
        foreach (var inbox in inboxes)
        {
            activities.QueueOutbound(new FederatedActivity
            {
                ActivityId = $"{activityId}:{Guid.NewGuid():N}",
                Username = viewer.Username,
                Type = type,
                PayloadJson = payload,
                Direction = ActivityDirection.Outbound,
                DestinationInbox = inbox,
                ObjectKey = boostId,
                RecipientActorId = recipients.GetValueOrDefault(inbox)
            });
        }
    }

    private string NewActivityId(HttpRequest request, AuthUser viewer) => $"{ActorUrl(request, viewer.Username)}#boosts/{Guid.NewGuid():N}";

    private string ActorUrl(HttpRequest request, string username) => urls.Absolute(request, $"/users/{username}");

    private async Task<BoostStats> StatsAsync(Guid postId, Guid viewerId, CancellationToken cancellationToken)
        => new(
            await db.AnnounceActivities.CountAsync(x => x.PostId == postId, cancellationToken),
            await db.AnnounceActivities.AnyAsync(x => x.PostId == postId && x.LocalUserId == viewerId, cancellationToken));

    private async Task<BoostStats> RemoteStatsAsync(Guid postId, Guid viewerId, CancellationToken cancellationToken)
        => new(
            await db.RemotePostBoosts.CountAsync(x => x.RemotePostId == postId, cancellationToken),
            await db.RemotePostBoosts.AnyAsync(x => x.RemotePostId == postId && x.LocalUserId == viewerId, cancellationToken));

    // A unique index refuses the row when the same boost is saved twice at once; the other copy won.
    private async Task SaveIgnoringDuplicateAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsDuplicate())
        {
            db.ChangeTracker.Clear();
        }
    }
}
