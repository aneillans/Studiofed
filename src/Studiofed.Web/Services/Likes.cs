using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

/// <summary>How many likes a post has, and whether the viewer is one of them.</summary>
public readonly record struct LikeStats(int Count, bool LikedByMe);

/// <summary>Someone who liked a post, for its owner's "Liked by" list.</summary>
public sealed record Liker(AccountSummary Account, DateTimeOffset LikedUtc);

/// <summary>
/// Likes of local posts (by local users and remote actors) and local users' likes of remote posts. Liking a local
/// post sends nothing; liking a remote post queues a Like to its author's inbox, and unliking queues its Undo.
/// </summary>
public interface ILikes
{
    /// <summary>Likes a local post as a local user. Liking twice keeps one like.</summary>
    Task<LikeStats> LikeAsync(Guid postId, Guid userId, CancellationToken cancellationToken = default);

    Task<LikeStats> UnlikeAsync(Guid postId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Likes a remote post and queues the Like. <paramref name="post"/> needs its RemoteActor loaded.</summary>
    Task<LikeStats> LikeRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default);

    /// <summary>Removes the like of a remote post and queues an Undo of the Like that was sent.</summary>
    Task<LikeStats> UnlikeRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default);

    /// <summary>Stats for each local post in <paramref name="postIds"/>, as seen by <paramref name="viewerId"/>.</summary>
    Task<IReadOnlyDictionary<Guid, LikeStats>> ForPostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default);

    /// <summary>Stats for each remote post: only likes from people here are known.</summary>
    Task<IReadOnlyDictionary<Guid, LikeStats>> ForRemotePostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default);

    Task<int> CountAsync(Guid postId, CancellationToken cancellationToken = default);

    /// <summary>Likers' actor ids, newest first: remote actors' URIs and local users' actor URLs.</summary>
    Task<IReadOnlyList<string>> ListActorIdsAsync(HttpRequest request, Guid postId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Who liked a local post, newest first, with names and pictures where they're known.</summary>
    Task<IReadOnlyList<Liker>> ListLikersAsync(HttpRequest request, Guid postId, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a Like of a local post, an Undo of one, or an actor's Delete of their own account, delivered to any
    /// inbox and signed by its actor. Anything else is ignored.
    /// </summary>
    Task HandleAsync(HttpRequest request, JsonElement activity, CancellationToken cancellationToken = default);
}

public sealed class Likes(
    AppDbContext db,
    IActivityPubService activityPub,
    IActivityRepository activities,
    PublicUrls urls,
    ILogger<Likes> logger) : ILikes
{
    public async Task<LikeStats> LikeAsync(Guid postId, Guid userId, CancellationToken cancellationToken = default)
    {
        if (!await db.LikeActivities.AnyAsync(x => x.PostId == postId && x.LocalUserId == userId, cancellationToken))
        {
            db.LikeActivities.Add(new LikeActivity
            {
                PostId = postId,
                LocalUserId = userId,
                ActivityId = $"local-like:{Guid.NewGuid():N}"
            });
            await SaveIgnoringDuplicateAsync(cancellationToken);
        }

        return await StatsAsync(postId, userId, cancellationToken);
    }

    public async Task<LikeStats> UnlikeAsync(Guid postId, Guid userId, CancellationToken cancellationToken = default)
    {
        var like = await db.LikeActivities.FirstOrDefaultAsync(x => x.PostId == postId && x.LocalUserId == userId, cancellationToken);
        if (like is not null)
        {
            db.LikeActivities.Remove(like);
            await db.SaveChangesAsync(cancellationToken);
        }

        return await StatsAsync(postId, userId, cancellationToken);
    }

    public async Task<LikeStats> LikeRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default)
    {
        if (!await db.RemotePostLikes.AnyAsync(x => x.RemotePostId == post.Id && x.LocalUserId == viewer.Id, cancellationToken))
        {
            var like = new RemotePostLike
            {
                RemotePostId = post.Id,
                LocalUserId = viewer.Id,
                ActivityId = $"{ActorUrl(request, viewer.Username)}#likes/{Guid.NewGuid():N}"
            };
            db.RemotePostLikes.Add(like);
            activities.QueueOutbound(new FederatedActivity
            {
                ActivityId = like.ActivityId,
                Username = viewer.Username,
                Type = "Like",
                PayloadJson = JsonSerializer.Serialize(activityPub.BuildLikeActivity(request, viewer.Username, post.Uri, like.ActivityId)),
                Direction = ActivityDirection.Outbound,
                DestinationInbox = post.RemoteActor!.Inbox,
                ObjectKey = like.ActivityId,
                RecipientActorId = post.RemoteActor.Uri
            });

            // The like and its activity are saved together. If a second click raced this one, neither is: that one's went.
            await SaveIgnoringDuplicateAsync(cancellationToken);
        }

        return await RemoteStatsAsync(post.Id, viewer.Id, cancellationToken);
    }

    public async Task<LikeStats> UnlikeRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default)
    {
        var like = await db.RemotePostLikes.FirstOrDefaultAsync(x => x.RemotePostId == post.Id && x.LocalUserId == viewer.Id, cancellationToken);
        if (like is not null)
        {
            db.RemotePostLikes.Remove(like);
            await activities.CancelWaitingAsync(like.ActivityId, cancellationToken: cancellationToken);
            activities.QueueOutbound(new FederatedActivity
            {
                ActivityId = $"{like.ActivityId}/undo",
                Username = viewer.Username,
                Type = "Undo",
                PayloadJson = JsonSerializer.Serialize(activityPub.BuildUndoActivity(request, viewer.Username, new
                {
                    id = like.ActivityId,
                    type = "Like",
                    actor = ActorUrl(request, viewer.Username),
                    @object = post.Uri
                })),
                Direction = ActivityDirection.Outbound,
                DestinationInbox = post.RemoteActor!.Inbox,
                ObjectKey = like.ActivityId,
                RecipientActorId = post.RemoteActor.Uri
            });
            await db.SaveChangesAsync(cancellationToken);
        }

        return await RemoteStatsAsync(post.Id, viewer.Id, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, LikeStats>> ForPostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default)
    {
        if (postIds.Count == 0)
        {
            return new Dictionary<Guid, LikeStats>();
        }

        var counts = await db.LikeActivities
            .Where(x => postIds.Contains(x.PostId))
            .GroupBy(x => x.PostId)
            .Select(g => new { PostId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.PostId, x => x.Count, cancellationToken);
        var mine = viewerId is { } viewer
            ? await db.LikeActivities.Where(x => postIds.Contains(x.PostId) && x.LocalUserId == viewer).Select(x => x.PostId).ToListAsync(cancellationToken)
            : [];

        return postIds.Distinct().ToDictionary(id => id, id => new LikeStats(counts.GetValueOrDefault(id), mine.Contains(id)));
    }

    public async Task<IReadOnlyDictionary<Guid, LikeStats>> ForRemotePostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default)
    {
        if (postIds.Count == 0)
        {
            return new Dictionary<Guid, LikeStats>();
        }

        var counts = await db.RemotePostLikes
            .Where(x => postIds.Contains(x.RemotePostId))
            .GroupBy(x => x.RemotePostId)
            .Select(g => new { PostId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.PostId, x => x.Count, cancellationToken);
        var mine = viewerId is { } viewer
            ? await db.RemotePostLikes.Where(x => postIds.Contains(x.RemotePostId) && x.LocalUserId == viewer).Select(x => x.RemotePostId).ToListAsync(cancellationToken)
            : [];

        return postIds.Distinct().ToDictionary(id => id, id => new LikeStats(counts.GetValueOrDefault(id), mine.Contains(id)));
    }

    public Task<int> CountAsync(Guid postId, CancellationToken cancellationToken = default)
        => db.LikeActivities.CountAsync(x => x.PostId == postId, cancellationToken);

    public async Task<IReadOnlyList<string>> ListActorIdsAsync(HttpRequest request, Guid postId, int limit, CancellationToken cancellationToken = default)
    {
        var likes = await db.LikeActivities.AsNoTracking()
            .Where(x => x.PostId == postId)
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .Select(x => new { x.RemoteActorId, Username = x.LocalUser == null ? null : x.LocalUser.Username })
            .ToListAsync(cancellationToken);

        return likes
            .Select(x => x.RemoteActorId ?? (x.Username is null ? null : ActorUrl(request, x.Username)))
            .Where(x => x is not null)
            .Select(x => x!)
            .ToList();
    }

    public async Task<IReadOnlyList<Liker>> ListLikersAsync(HttpRequest request, Guid postId, int limit, CancellationToken cancellationToken = default)
    {
        var likes = await db.LikeActivities.AsNoTracking()
            .Include(x => x.LocalUser)
            .Where(x => x.PostId == postId)
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);

        var remoteIds = likes.Where(x => x.LocalUser is null && x.RemoteActorId is not null).Select(x => x.RemoteActorId!).Distinct().ToList();
        var actors = await db.RemoteActors.AsNoTracking()
            .Where(x => remoteIds.Contains(x.Uri))
            .ToDictionaryAsync(x => x.Uri, cancellationToken);
        var localDomain = urls.HandleDomain(request);
        await CustomEmojis.AttachAsync(db, [.. likes.Select(x => x.LocalUser), .. actors.Values], cancellationToken);

        return likes
            .Where(like => like.LocalUser is not null || like.RemoteActorId is not null)
            .Select(like => like.LocalUser is { } user
                ? new Liker(AccountSummary.Local(user, localDomain), like.CreatedUtc)
                : new Liker(AccountSummary.RemoteOrUri(like.RemoteActorId!, actors), like.CreatedUtc))
            .ToList();
    }

    public async Task HandleAsync(HttpRequest request, JsonElement activity, CancellationToken cancellationToken = default)
    {
        var actor = InboxTrust.ActorOf(activity);
        if (actor is null)
        {
            return;
        }

        switch (Text(activity, "type"))
        {
            case "Like":
                await StoreAsync(request, actor, activity, cancellationToken);
                break;
            case "Undo":
                await UndoAsync(request, actor, activity, cancellationToken);
                break;
            case "Delete" when IdOf(activity, "object") == actor:
                // The account itself is gone.
                db.LikeActivities.RemoveRange(db.LikeActivities.Where(x => x.RemoteActorId == actor));
                await db.SaveChangesAsync(cancellationToken);
                break;
        }
    }

    private async Task StoreAsync(HttpRequest request, string actor, JsonElement activity, CancellationToken cancellationToken)
    {
        if (await LocalPostIdAsync(IdOf(activity, "object"), request, cancellationToken) is not { } postId)
        {
            return;
        }

        var post = await db.ImagePosts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == postId, cancellationToken);
        if (post is null
            || await InboundChecks.IsBlockedAsync(db, actor, cancellationToken)
            || !await InboundChecks.CanSeeAsync(db, post, actor, cancellationToken)
            || await db.LikeActivities.AnyAsync(x => x.PostId == postId && x.RemoteActorId == actor, cancellationToken))
        {
            return;
        }

        db.LikeActivities.Add(new LikeActivity
        {
            PostId = postId,
            RemoteActorId = actor,
            ActivityId = Text(activity, "id") is { Length: > 0 and <= 2048 } id ? id : $"{actor}#likes/{Guid.NewGuid():N}"
        });
        if (await SaveIgnoringDuplicateAsync(cancellationToken))
        {
            logger.LogInformation("{Actor} liked post {PostId}", actor, postId);
        }
    }

    // An Undo names the Like by id (as a string, or the Like itself); a Like without a usable id is matched by its
    // post. Only the actor who liked can undo it.
    private async Task UndoAsync(HttpRequest request, string actor, JsonElement activity, CancellationToken cancellationToken)
    {
        if (!activity.TryGetProperty("object", out var obj))
        {
            return;
        }

        var likeId = obj.ValueKind == JsonValueKind.String ? obj.GetString() : Text(obj, "id");
        var like = likeId is null
            ? null
            : await db.LikeActivities.FirstOrDefaultAsync(x => x.ActivityId == likeId && x.RemoteActorId == actor, cancellationToken);

        if (like is null && Text(obj, "type") == "Like" && await LocalPostIdAsync(IdOf(obj, "object"), request, cancellationToken) is { } postId)
        {
            like = await db.LikeActivities.FirstOrDefaultAsync(x => x.PostId == postId && x.RemoteActorId == actor, cancellationToken);
        }

        if (like is not null)
        {
            db.LikeActivities.Remove(like);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private Task<Guid?> LocalPostIdAsync(string? objectId, HttpRequest request, CancellationToken cancellationToken)
        => InboundChecks.LocalPostIdAsync(db, urls, objectId, request, cancellationToken);

    private async Task<LikeStats> StatsAsync(Guid postId, Guid viewerId, CancellationToken cancellationToken)
        => new(
            await db.LikeActivities.CountAsync(x => x.PostId == postId, cancellationToken),
            await db.LikeActivities.AnyAsync(x => x.PostId == postId && x.LocalUserId == viewerId, cancellationToken));

    private async Task<LikeStats> RemoteStatsAsync(Guid postId, Guid viewerId, CancellationToken cancellationToken)
        => new(
            await db.RemotePostLikes.CountAsync(x => x.RemotePostId == postId, cancellationToken),
            await db.RemotePostLikes.AnyAsync(x => x.RemotePostId == postId && x.LocalUserId == viewerId, cancellationToken));

    // False when a unique index refused the row: the same like arrived twice at once, and the other copy won.
    private async Task<bool> SaveIgnoringDuplicateAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex.IsDuplicate())
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private string ActorUrl(HttpRequest request, string username) => urls.Absolute(request, $"/users/{username}");

    private static string? Text(JsonElement element, string property) => InboundChecks.Text(element, property);

    private static string? IdOf(JsonElement element, string property) => InboundChecks.IdOf(element, property);
}
