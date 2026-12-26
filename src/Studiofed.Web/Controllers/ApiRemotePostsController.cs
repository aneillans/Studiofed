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
/// Posts kept from other servers. Public and unlisted ones are readable by anyone, or only by people signed in here
/// when <c>Federation:RemoteContentAccess</c> is <c>Authenticated</c>; followers-only ones only by local users with
/// an accepted follow of the author.
/// </summary>
[AppScopes(Read = AppScopes.Read, Write = AppScopes.WriteLikes)]
[ApiController]
[Route("api/remote-posts")]
public sealed class ApiRemotePostsController(AppDbContext db, IAuthService authService, ILikes likes, ILocalBoosts boosts, IOptions<FederationOptions>? options = null) : ControllerBase
{
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var (allowed, viewer) = await ReaderAsync(authService, Request, options, cancellationToken);
        if (!allowed)
        {
            return Unauthorized();
        }

        var post = await VisibleTo(db, viewer?.Id, followedOnly: false).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (post is null)
        {
            return NotFound();
        }

        var stats = await likes.ForRemotePostsAsync([post.Id], viewer?.Id, cancellationToken);
        var boostStats = await boosts.ForRemotePostsAsync([post.Id], viewer?.Id, cancellationToken);
        await DomainBlocks.HideRejectedMediaAsync(db, [post], cancellationToken);
        await CustomEmojis.AttachAsync(db, [post], cancellationToken);
        return Ok(RemotePostResponses.ToResponse(post, stats.GetValueOrDefault(post.Id), boostStats.GetValueOrDefault(post.Id)));
    }

    /// <summary>Likes a remote post the caller can see and sends a Like to its author's server.</summary>
    [HttpPost("{id:guid}/like")]
    public Task<IActionResult> Like(Guid id, CancellationToken cancellationToken) => SetLikeAsync(id, like: true, cancellationToken);

    /// <summary>Removes the caller's like and sends an Undo of it to the author's server.</summary>
    [HttpDelete("{id:guid}/like")]
    public Task<IActionResult> Unlike(Guid id, CancellationToken cancellationToken) => SetLikeAsync(id, like: false, cancellationToken);

    /// <summary>
    /// Boosts a public or unlisted remote post to the caller's followers, and tells its author's server. Boosting twice
    /// keeps one boost.
    /// </summary>
    [HttpPost("{id:guid}/boost")]
    [AppScope(AppScopes.WriteBoosts)]
    public Task<IActionResult> Boost(Guid id, CancellationToken cancellationToken) => SetBoostAsync(id, boost: true, cancellationToken);

    /// <summary>Removes the caller's boost and sends an Undo of it to their followers and the author's server.</summary>
    [HttpDelete("{id:guid}/boost")]
    [AppScope(AppScopes.WriteBoosts)]
    public Task<IActionResult> Unboost(Guid id, CancellationToken cancellationToken) => SetBoostAsync(id, boost: false, cancellationToken);

    /// <summary>The posts kept from one remote account (<c>handle</c> = user@server), newest first.</summary>
    [HttpGet]
    public async Task<IActionResult> ListForAccount([FromQuery] string handle, [FromQuery] int limit = 60, [FromQuery] DateTimeOffset? before = null, CancellationToken cancellationToken = default)
    {
        var (allowed, viewer) = await ReaderAsync(authService, Request, options, cancellationToken);
        if (!allowed)
        {
            return Unauthorized();
        }

        var parts = (handle ?? string.Empty).Trim().TrimStart('@').Split('@');
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
        {
            return ValidationProblem("handle must look like user@server.");
        }

        var (username, domain) = (parts[0].ToLower(), parts[1].ToLower());
        var query = VisibleTo(db, viewer?.Id, followedOnly: false).Where(x => x.RemoteActor!.Username.ToLower() == username && x.RemoteActor.Domain.ToLower() == domain);
        if (before is { } cursor)
        {
            query = query.Where(x => x.PublishedUtc < cursor);
        }

        var posts = await query.OrderByDescending(x => x.PublishedUtc).Take(Math.Clamp(limit, 1, 100)).ToListAsync(cancellationToken);
        var stats = await likes.ForRemotePostsAsync([.. posts.Select(p => p.Id)], viewer?.Id, cancellationToken);
        var boostStats = await boosts.ForRemotePostsAsync([.. posts.Select(p => p.Id)], viewer?.Id, cancellationToken);
        await DomainBlocks.HideRejectedMediaAsync(db, posts, cancellationToken);
        await CustomEmojis.AttachAsync(db, posts, cancellationToken);
        return Ok(posts.Select(p => RemotePostResponses.ToResponse(p, stats.GetValueOrDefault(p.Id), boostStats.GetValueOrDefault(p.Id))).ToList());
    }

    private async Task<IActionResult> SetBoostAsync(Guid id, bool boost, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        var post = await Visible(viewer.Id, undoing: !boost).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (post is null)
        {
            return NotFound();
        }

        // Followers-only posts can't be boosted; a boost can always be undone.
        if (boost && post.Visibility == RemotePostVisibility.FollowersOnly)
        {
            return UnprocessableEntity(new { error = "Only public and unlisted posts can be boosted." });
        }

        var stats = boost
            ? await boosts.BoostRemoteAsync(Request, viewer, post, cancellationToken)
            : await boosts.UnboostRemoteAsync(Request, viewer, post, cancellationToken);
        return Ok(new { boostCount = stats.Count, boostedByMe = stats.BoostedByMe });
    }

    private async Task<IActionResult> SetLikeAsync(Guid id, bool like, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        var post = await Visible(viewer.Id, undoing: !like).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (post is null)
        {
            return NotFound();
        }

        var stats = like
            ? await likes.LikeRemoteAsync(Request, viewer, post, cancellationToken)
            : await likes.UnlikeRemoteAsync(Request, viewer, post, cancellationToken);
        return Ok(new { likeCount = stats.Count, likedByMe = stats.LikedByMe });
    }

    // Remote posts this viewer may read, leaving out blocked accounts and servers.
    private IQueryable<RemotePost> Visible(Guid viewerId, bool undoing) => VisibleTo(db, viewerId, followedOnly: false, undoing);

    /// <summary>
    /// Whether the caller may read remote posts at all (everyone, unless <c>Federation:RemoteContentAccess</c> says
    /// signed-in only), and who they are if signed in.
    /// </summary>
    internal static async Task<(bool Allowed, AuthUser? Viewer)> ReaderAsync(IAuthService authService, HttpRequest request, IOptions<FederationOptions>? options, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(request.Headers.Authorization.ToString(), cancellationToken);
        var open = (options?.Value.RemoteContentAccess ?? RemoteContentAccess.Public) == RemoteContentAccess.Public;
        return (viewer is not null || open, viewer);
    }

    /// <summary>
    /// Remote posts a viewer (or, with null, a signed-out visitor) may read: followed authors' posts, plus anyone's
    /// public and unlisted posts unless <paramref name="followedOnly"/>. Blocked accounts and suspended servers (and
    /// their subdomains) are left out, and so is a post with nothing to show until its media could be checked, unless
    /// <paramref name="undoing"/>: a like or boost of it can be taken back all the same.
    /// </summary>
    internal static IQueryable<RemotePost> VisibleTo(AppDbContext db, Guid? viewerId, bool followedOnly, bool undoing = false)
    {
        var followed = db.RemoteFollows
            .Where(f => f.LocalUserId == viewerId && f.State == RemoteFollowState.Accepted)
            .Select(f => f.RemoteActorId);

        return db.RemotePosts
            .AsNoTracking()
            .Include(x => x.RemoteActor)
            .Include(x => x.Media.OrderBy(m => m.Position))
            .Where(x => followed.Contains(x.RemoteActorId)
                || (!followedOnly && x.Visibility != RemotePostVisibility.FollowersOnly))
            .Where(x => undoing || x.MediaCheckUtc == null || x.Media.Any(m => m.Kind == RemoteMediaKind.Image || m.Kind == RemoteMediaKind.Gif))
            .Where(x => !db.BlockedDomains.Any(b => b.Severity == DomainBlockSeverity.Suspend && (x.RemoteActor!.Domain.ToLower() == b.Domain.ToLower() || x.RemoteActor!.Domain.ToLower().EndsWith("." + b.Domain.ToLower()))))
            .Where(x => !db.BlockedUsers.Any(b => b.RemoteActorId == x.RemoteActor!.Uri && !b.ShadowSilence));
    }
}
