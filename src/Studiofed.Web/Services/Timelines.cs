using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

/// <summary>
/// One place in a timeline: a post here (<see cref="Post"/>) or a remote post (<see cref="RemotePost"/>), placed at
/// <see cref="At"/>. A post there because it was boosted has the boost: <see cref="RemoteBoost"/> by a remote account,
/// or <see cref="LocalBoost"/> by someone here.
/// </summary>
public sealed record TimelineEntry(DateTimeOffset At, ImagePost? Post, RemotePost? RemotePost, RemoteBoost? RemoteBoost = null, LocalBoost? LocalBoost = null)
{
    public Guid PostId => Post?.Id ?? RemotePost!.Id;
}

/// <summary>A page of a timeline, and the time the next one comes before: null on the last.</summary>
public sealed record TimelinePage(IReadOnlyList<TimelineEntry> Entries, DateTimeOffset? Next);

/// <summary>
/// The posts of the home feed and the federated timeline, newest first, for the web app's API and the Mastodon API
/// alike. Custom emoji are attached and media from servers blocked with reject media are hidden.
/// </summary>
public static class Timelines
{
    /// <summary>
    /// The viewer's home feed: their own posts, those of people here they follow, those kept from remote accounts they
    /// follow, and posts boosted by any of these, themselves included (placed by when they were boosted). Followed
    /// accounts' unlisted and followers-only posts are included; private posts never are. A post shows once, at its
    /// newest place.
    /// </summary>
    public static async Task<TimelinePage> HomeAsync(
        AppDbContext db, ILocalBoosts localBoosts, Guid viewerId, int limit, DateTimeOffset? before, CancellationToken cancellationToken = default)
    {
        var followed = db.FollowRequests
            .Where(f => f.FollowerUserId == viewerId && f.Approved && !f.Rejected)
            .Select(f => f.LocalUserId);

        var query = db.ImagePosts
            .AsNoTracking()
            .Include(x => x.Owner)
            .Include(x => x.Media.OrderBy(m => m.Position))
            .Where(x => x.OwnerId == viewerId || (followed.Contains(x.OwnerId) && x.Visibility != PostVisibility.Private));

        if (before is { } cursor)
        {
            query = query.Where(x => x.CreatedUtc < cursor);
        }

        var posts = await query
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var remote = ApiRemotePostsController.VisibleTo(db, viewerId, followedOnly: true);
        if (before is { } remoteCursor)
        {
            remote = remote.Where(x => x.PublishedUtc < remoteCursor);
        }

        var remotePosts = await remote
            .OrderByDescending(x => x.PublishedUtc)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var boosts = await RemoteBoostsFor(db, viewerId, before).Take(limit + 1).ToListAsync(cancellationToken);
        var boostersHere = await followed.ToListAsync(cancellationToken);
        boostersHere.Add(viewerId);
        var ownBoosts = await localBoosts.ListAsync(boostersHere, before, limit + 1, cancellationToken);

        await DomainBlocks.HideRejectedMediaAsync(db, [.. remotePosts, .. boosts.Select(b => b.RemotePost)], cancellationToken);
        await CustomEmojis.AttachAsync(db, [.. posts, .. remotePosts, .. boosts.Select(b => b.RemotePost), .. boosts.Select(b => b.Booster)], cancellationToken);

        var (entries, next) = NextPage.Of(
            limit,
            x => x.PostId,
            x => x.At,
            [.. posts.Select(p => new TimelineEntry(p.CreatedUtc, p, null))],
            [.. remotePosts.Select(p => new TimelineEntry(p.PublishedUtc, null, p))],
            [.. boosts.Select(b => new TimelineEntry(b.BoostedUtc, null, b.RemotePost, RemoteBoost: b))],
            [.. ownBoosts.Select(b => new TimelineEntry(b.BoostedUtc, b.Post, b.RemotePost, LocalBoost: b))]);
        return new TimelinePage(entries, next);
    }

    /// <summary>
    /// The federated timeline, as on Mastodon: every public post this server knows of, newest first. That's public
    /// posts from here (unless <paramref name="includeLocal"/> is false), and, when <paramref name="remoteAllowed"/>
    /// and <paramref name="includeRemote"/>, public posts kept from other servers. Accounts and servers that are
    /// blocked or limited are left out.
    /// </summary>
    public static async Task<TimelinePage> PublicAsync(
        AppDbContext db,
        IImageRepository images,
        Guid? viewerId,
        bool remoteAllowed,
        int limit,
        string? tag,
        DateTimeOffset? before,
        bool includeLocal = true,
        bool includeRemote = true,
        CancellationToken cancellationToken = default)
    {
        var local = includeLocal ? await images.ListPublicAsync(limit + 1, tag, before, cancellationToken) : [];

        List<RemotePost> remote = [];
        if (remoteAllowed && includeRemote)
        {
            // As on Mastodon, limited (silenced) accounts and servers stay out of public timelines, followed or not.
            var query = ApiRemotePostsController.VisibleTo(db, viewerId, followedOnly: false)
                .Where(x => x.Visibility == RemotePostVisibility.Public)
                .Where(x => !db.BlockedUsers.Any(b => b.RemoteActorId == x.RemoteActor!.Uri && b.ShadowSilence))
                .Where(x => !db.BlockedDomains.Any(b => b.Severity == DomainBlockSeverity.Silence && (x.RemoteActor!.Domain.ToLower() == b.Domain.ToLower() || x.RemoteActor.Domain.ToLower().EndsWith("." + b.Domain.ToLower()))));
            var cleanTag = string.IsNullOrWhiteSpace(tag) ? string.Empty : PostTags.Clean(tag);
            if (cleanTag.Length > 0)
            {
                query = query.Where(x => x.Tags.Contains(cleanTag));
            }

            if (before is { } cursor)
            {
                query = query.Where(x => x.PublishedUtc < cursor);
            }

            remote = await query.OrderByDescending(x => x.PublishedUtc).Take(limit + 1).ToListAsync(cancellationToken);
            await DomainBlocks.HideRejectedMediaAsync(db, remote, cancellationToken);
            await CustomEmojis.AttachAsync(db, remote, cancellationToken);
        }

        var (entries, next) = NextPage.Of(
            limit,
            x => x.PostId,
            x => x.At,
            [.. local.Select(p => new TimelineEntry(p.CreatedUtc, p, null))],
            [.. remote.Select(p => new TimelineEntry(p.PublishedUtc, null, p))]);
        return new TimelinePage(entries, next);
    }

    // Boosts by remote accounts the viewer follows, of posts the viewer may read, newest first.
    private static IQueryable<RemoteBoost> RemoteBoostsFor(AppDbContext db, Guid viewerId, DateTimeOffset? before)
    {
        var following = db.RemoteFollows
            .Where(f => f.LocalUserId == viewerId && f.State == RemoteFollowState.Accepted)
            .Select(f => f.RemoteActorId);
        var readable = ApiRemotePostsController.VisibleTo(db, viewerId, followedOnly: false).Select(p => p.Id);

        var boosts = db.RemoteBoosts
            .AsNoTracking()
            .Include(b => b.Booster)
            .Include(b => b.RemotePost!).ThenInclude(p => p.RemoteActor)
            .Include(b => b.RemotePost!).ThenInclude(p => p.Media)
            .Where(b => following.Contains(b.BoosterId) && readable.Contains(b.RemotePostId))
            .Where(b => !db.BlockedUsers.Any(x => x.RemoteActorId == b.Booster!.Uri && !x.ShadowSilence))
            .Where(b => !db.BlockedDomains.Any(x => x.Severity == DomainBlockSeverity.Suspend && (b.Booster!.Domain.ToLower() == x.Domain.ToLower() || b.Booster.Domain.ToLower().EndsWith("." + x.Domain.ToLower()))));
        if (before is { } cursor)
        {
            boosts = boosts.Where(b => b.BoostedUtc < cursor);
        }

        return boosts.OrderByDescending(b => b.BoostedUtc);
    }
}
