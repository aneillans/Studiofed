using Studiofed.Web.Middleware;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Controllers;

/// <summary>
/// The signed-in user's home feed, newest first: their own posts, those of people here they follow, those kept from
/// remote accounts they follow, and posts boosted by any of these, themselves included (placed by when they were
/// boosted). Followed accounts' unlisted and followers-only posts are included; private posts never are. A post shows
/// once, at its newest place. The Link header has the next page's address.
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
        var (entries, next) = await Timelines.HomeAsync(db, localBoosts, viewer.Id, limit, before, cancellationToken);
        NextPage.SetLink(Request, next);

        var localIds = entries.Where(e => e.Post is not null).Select(e => e.PostId).ToList();
        var remoteIds = entries.Where(e => e.Post is null).Select(e => e.PostId).ToList();
        var localLikes = await likes.ForPostsAsync(localIds, viewer.Id, cancellationToken);
        var remoteLikes = await likes.ForRemotePostsAsync(remoteIds, viewer.Id, cancellationToken);
        var localBoostStats = await localBoosts.ForPostsAsync(localIds, viewer.Id, cancellationToken);
        var remoteBoostStats = await localBoosts.ForRemotePostsAsync(remoteIds, viewer.Id, cancellationToken);
        var domain = Watermarks.HandleDomain(Request);

        var page = entries.Select(e => e switch
        {
            { LocalBoost: { } b } => b.Post is null
                ? BoostedBy.ToResponse(b, remoteLikes.GetValueOrDefault(b.PostId), remoteBoostStats.GetValueOrDefault(b.PostId), domain)
                : BoostedBy.ToResponse(b, localLikes.GetValueOrDefault(b.PostId), localBoostStats.GetValueOrDefault(b.PostId), domain),
            { RemoteBoost: { } b } => RemotePostResponses.ToResponse(b.RemotePost!, remoteLikes.GetValueOrDefault(b.RemotePostId), remoteBoostStats.GetValueOrDefault(b.RemotePostId), BoostedBy.Remote(b)),
            { Post: { } p } => ApiImagesController.ToResponse(p, localLikes.GetValueOrDefault(p.Id), domain, localBoostStats.GetValueOrDefault(p.Id)),
            _ => RemotePostResponses.ToResponse(e.RemotePost!, remoteLikes.GetValueOrDefault(e.PostId), remoteBoostStats.GetValueOrDefault(e.PostId))
        }).ToList();

        return Ok(page);
    }
}
