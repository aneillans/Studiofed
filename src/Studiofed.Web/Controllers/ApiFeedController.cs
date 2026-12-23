using Studiofed.Web.Middleware;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Controllers;

/// <summary>
/// The signed-in user's home feed, newest first: their own posts, those of people here they follow, those kept from
/// remote accounts they follow, and posts boosted by any of these, themselves included (placed by when they were
/// boosted). Followed accounts' unlisted and followers-only posts are included; private posts never are. A post shows
/// once, at its newest place.
/// </summary>
[AppScopes(Read = AppScopes.Read)]
[ApiController]
[Route("api/feed")]
public sealed class ApiFeedController(AppDbContext db, IAuthService authService, ILikes likes, ILocalBoosts localBoosts) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] int limit = 30, [FromQuery] DateTimeOffset? before = null, CancellationToken cancellationToken = default)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        limit = Math.Clamp(limit, 1, 100);
        var followed = db.FollowRequests
            .Where(f => f.FollowerUserId == viewer.Id && f.Approved && !f.Rejected)
            .Select(f => f.LocalUserId);

        var query = db.ImagePosts
            .AsNoTracking()
            .Include(x => x.Owner)
            .Include(x => x.Media.OrderBy(m => m.Position))
            .Where(x => x.OwnerId == viewer.Id || (followed.Contains(x.OwnerId) && x.Visibility != PostVisibility.Private));

        if (before is { } cursor)
        {
            query = query.Where(x => x.CreatedUtc < cursor);
        }

        var posts = await query
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);

        var remote = ApiRemotePostsController.VisibleTo(db, viewer.Id, followedOnly: true);
        if (before is { } remoteCursor)
        {
            remote = remote.Where(x => x.PublishedUtc < remoteCursor);
        }

        var remotePosts = await remote
            .OrderByDescending(x => x.PublishedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);

        var boosts = await BoostsFor(viewer.Id, before).Take(limit).ToListAsync(cancellationToken);
        var boostersHere = await followed.ToListAsync(cancellationToken);
        boostersHere.Add(viewer.Id);
        var ownBoosts = await localBoosts.ListAsync(boostersHere, before, limit, cancellationToken);

        var localIds = posts.Select(p => p.Id).Concat(ownBoosts.Where(b => b.Post is not null).Select(b => b.PostId)).Distinct().ToList();
        var remoteIds = remotePosts.Select(p => p.Id).Concat(boosts.Select(b => b.RemotePostId)).Concat(ownBoosts.Where(b => b.RemotePost is not null).Select(b => b.PostId)).Distinct().ToList();
        var localLikes = await likes.ForPostsAsync(localIds, viewer.Id, cancellationToken);
        var remoteLikes = await likes.ForRemotePostsAsync(remoteIds, viewer.Id, cancellationToken);
        var localBoostStats = await localBoosts.ForPostsAsync(localIds, viewer.Id, cancellationToken);
        var remoteBoostStats = await localBoosts.ForRemotePostsAsync(remoteIds, viewer.Id, cancellationToken);
        var domain = Watermarks.HandleDomain(Request);
        await DomainBlocks.HideRejectedMediaAsync(db, [.. remotePosts, .. boosts.Select(b => b.RemotePost)], cancellationToken);
        await CustomEmojis.AttachAsync(db, [.. posts, .. remotePosts, .. boosts.Select(b => b.RemotePost), .. boosts.Select(b => b.Booster)], cancellationToken);

        // Each list is newest first; the page is the newest of them, so "before" the last item continues it.
        var page = posts.Select(p => (Key: p.Id, At: p.CreatedUtc, Response: ApiImagesController.ToResponse(p, localLikes.GetValueOrDefault(p.Id), domain, localBoostStats.GetValueOrDefault(p.Id))))
            .Concat(remotePosts.Select(p => (Key: p.Id, At: p.PublishedUtc, Response: RemotePostResponses.ToResponse(p, remoteLikes.GetValueOrDefault(p.Id), remoteBoostStats.GetValueOrDefault(p.Id)))))
            .Concat(boosts.Select(b => (Key: b.RemotePostId, At: b.BoostedUtc, Response: RemotePostResponses.ToResponse(b.RemotePost!, remoteLikes.GetValueOrDefault(b.RemotePostId), remoteBoostStats.GetValueOrDefault(b.RemotePostId), BoostedBy.Remote(b)))))
            .Concat(ownBoosts.Select(b => (Key: b.PostId, At: b.BoostedUtc, Response: b.Post is null
                ? BoostedBy.ToResponse(b, remoteLikes.GetValueOrDefault(b.PostId), remoteBoostStats.GetValueOrDefault(b.PostId), domain)
                : BoostedBy.ToResponse(b, localLikes.GetValueOrDefault(b.PostId), localBoostStats.GetValueOrDefault(b.PostId), domain))))
            .GroupBy(x => x.Key)
            .Select(g => g.MaxBy(x => x.At))
            .OrderByDescending(x => x.At)
            .Take(limit)
            .Select(x => x.Response)
            .ToList();

        return Ok(page);
    }

    // Boosts by remote accounts the viewer follows, of posts the viewer may read, newest first.
    private IQueryable<RemoteBoost> BoostsFor(Guid viewerId, DateTimeOffset? before)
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
            .Where(b => !db.BlockedUsers.Any(x => x.RemoteActorId == b.Booster!.Uri))
            .Where(b => !db.BlockedDomains.Any(x => x.Severity == DomainBlockSeverity.Suspend && (b.Booster!.Domain.ToLower() == x.Domain.ToLower() || b.Booster.Domain.ToLower().EndsWith("." + x.Domain.ToLower()))));
        if (before is { } cursor)
        {
            boosts = boosts.Where(b => b.BoostedUtc < cursor);
        }

        return boosts.OrderByDescending(b => b.BoostedUtc);
    }
}
