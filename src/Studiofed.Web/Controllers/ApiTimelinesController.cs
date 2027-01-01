using Studiofed.Web.Middleware;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Controllers;

/// <summary>
/// The federated timeline, as on Mastodon: every public post this server knows of, newest first. That's public posts
/// from here, and public posts kept from other servers, whether someone here follows their author or a relay brought
/// them. Blocked accounts and suspended or limited servers are left out. Remote posts follow Federation:RemoteContentAccess: when it asks for
/// sign-in, a signed-out visitor sees only this server's posts. The Link header has the next page's address.
/// </summary>
[AppScopes(Read = AppScopes.Read)]
[ApiController]
[Route("api/timelines")]
public sealed class ApiTimelinesController(
    AppDbContext db,
    IImageRepository images,
    IAuthService authService,
    ILikes likes,
    ILocalBoosts boosts,
    IOptions<FederationOptions>? options = null) : ControllerBase
{
    [HttpGet("federated")]
    public async Task<IActionResult> Federated([FromQuery] int limit = 30, [FromQuery] string? tag = null, [FromQuery] DateTimeOffset? before = null, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);

        var (entries, next) = await Timelines.PublicAsync(db, images, viewer?.Id, remoteAllowed, limit, tag, before, cancellationToken: cancellationToken);
        NextPage.SetLink(Request, next);

        var localIds = entries.Where(e => e.Post is not null).Select(e => e.PostId).ToList();
        var remoteIds = entries.Where(e => e.Post is null).Select(e => e.PostId).ToList();
        var localLikes = await likes.ForPostsAsync(localIds, viewer?.Id, cancellationToken);
        var remoteLikes = await likes.ForRemotePostsAsync(remoteIds, viewer?.Id, cancellationToken);
        var localBoosts = await boosts.ForPostsAsync(localIds, viewer?.Id, cancellationToken);
        var remoteBoosts = await boosts.ForRemotePostsAsync(remoteIds, viewer?.Id, cancellationToken);

        var page = entries.Select(e => e.Post is { } p
                ? ApiImagesController.ToResponse(p, localLikes.GetValueOrDefault(p.Id), Watermarks.HandleDomain(Request), localBoosts.GetValueOrDefault(p.Id))
                : RemotePostResponses.ToResponse(e.RemotePost!, remoteLikes.GetValueOrDefault(e.PostId), remoteBoosts.GetValueOrDefault(e.PostId)))
            .ToList();

        return Ok(page);
    }
}
