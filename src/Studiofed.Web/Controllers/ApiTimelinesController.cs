using Studiofed.Web.Middleware;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Controllers;

/// <summary>
/// The federated timeline, as on Mastodon: every public post this server knows of, newest first. That's public posts
/// from here, and public posts kept from other servers, whether someone here follows their author or a relay brought
/// them. Blocked accounts and suspended or limited servers are left out. Remote posts follow Federation:RemoteContentAccess: when it asks for
/// sign-in, a signed-out visitor sees only this server's posts.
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

        var local = await images.ListPublicAsync(limit, tag, before, cancellationToken);

        List<RemotePost> remote = [];
        if (remoteAllowed)
        {
            // As on Mastodon, limited (silenced) servers stay out of public timelines, followed or not.
            var query = ApiRemotePostsController.VisibleTo(db, viewer?.Id, followedOnly: false)
                .Where(x => x.Visibility == RemotePostVisibility.Public)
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

            remote = await query.OrderByDescending(x => x.PublishedUtc).Take(limit).ToListAsync(cancellationToken);
            await DomainBlocks.HideRejectedMediaAsync(db, remote, cancellationToken);
            await CustomEmojis.AttachAsync(db, remote, cancellationToken);
        }

        var localLikes = await likes.ForPostsAsync([.. local.Select(p => p.Id)], viewer?.Id, cancellationToken);
        var remoteLikes = await likes.ForRemotePostsAsync([.. remote.Select(p => p.Id)], viewer?.Id, cancellationToken);
        var localBoosts = await boosts.ForPostsAsync([.. local.Select(p => p.Id)], viewer?.Id, cancellationToken);
        var remoteBoosts = await boosts.ForRemotePostsAsync([.. remote.Select(p => p.Id)], viewer?.Id, cancellationToken);

        // Both lists are newest first; the page is the newest of them, so "before" the last item continues it.
        var page = local.Select(p => (At: p.CreatedUtc, Response: ApiImagesController.ToResponse(p, localLikes.GetValueOrDefault(p.Id), Watermarks.HandleDomain(Request), localBoosts.GetValueOrDefault(p.Id))))
            .Concat(remote.Select(p => (At: p.PublishedUtc, Response: RemotePostResponses.ToResponse(p, remoteLikes.GetValueOrDefault(p.Id), remoteBoosts.GetValueOrDefault(p.Id)))))
            .OrderByDescending(x => x.At)
            .Take(limit)
            .Select(x => x.Response)
            .ToList();

        return Ok(page);
    }
}
