using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Mastodon's timelines (docs.joinmastodon.org/methods/timelines) over the home feed and the federated timeline. See
/// <see cref="Timelines"/> for what each holds and <see cref="MastodonPage"/> for paging.
/// </summary>
[AppScopes(Read = AppScopes.Read)]
[ApiController]
public sealed class MastodonTimelinesController(
    AppDbContext db,
    IImageRepository images,
    IAuthService authService,
    ILocalBoosts localBoosts,
    MastodonEntities entities,
    MastodonLookup lookup,
    PublicUrls urls,
    IOptions<FederationOptions>? options = null) : ControllerBase
{
    [HttpGet("/api/v1/timelines/home")]
    public async Task<IActionResult> Home(CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var page = await MastodonPage.ReadAsync(Request, id => lookup.StatusTimeAsync(id, cancellationToken));
        var (entries, _) = await Timelines.HomeAsync(db, localBoosts, viewer.Id, page.Limit, page.Before, cancellationToken);
        return await RespondAsync(page, entries, viewer, cancellationToken);
    }

    /// <summary>Public posts: <c>local</c> for this server's only, <c>remote</c> for other servers' only.</summary>
    [HttpGet("/api/v1/timelines/public")]
    public Task<IActionResult> Public([FromQuery] bool local = false, [FromQuery] bool remote = false, CancellationToken cancellationToken = default)
        => PublicAsync(null, local, remote, cancellationToken);

    [HttpGet("/api/v1/timelines/tag/{hashtag}")]
    public Task<IActionResult> Tag(string hashtag, [FromQuery] bool local = false, [FromQuery] bool remote = false, CancellationToken cancellationToken = default)
        => PublicAsync(PostTags.Clean(hashtag), local, remote, cancellationToken);

    private async Task<IActionResult> PublicAsync(string? tag, bool local, bool remote, CancellationToken cancellationToken)
    {
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var page = await MastodonPage.ReadAsync(Request, id => lookup.StatusTimeAsync(id, cancellationToken));
        var (entries, _) = await Timelines.PublicAsync(
            db, images, viewer?.Id, remoteAllowed, page.Limit, tag, page.Before, includeLocal: !remote, includeRemote: !local, cancellationToken: cancellationToken);
        return await RespondAsync(page, entries, viewer, cancellationToken);
    }

    private async Task<IActionResult> RespondAsync(MastodonPage page, IReadOnlyList<TimelineEntry> entries, AuthUser? viewer, CancellationToken cancellationToken)
    {
        var sources = page.Newer(entries, e => e.At).Select(StatusSource.From).ToList();
        MastodonPage.SetLink(Request, urls, [.. sources.Select(s => (s.Reblog?.Id ?? s.Id).ToString())]);
        return Ok(await entities.StatusesAsync(Request, sources, viewer?.Id, cancellationToken));
    }
}

/// <summary>Mastodon's error bodies: <c>{"error": "..."}</c>.</summary>
internal static class MastodonErrors
{
    public static ObjectResult Unauthorized() => new(new { error = "The access token is invalid" }) { StatusCode = StatusCodes.Status401Unauthorized };

    public static ObjectResult NotFound() => new(new { error = "Record not found" }) { StatusCode = StatusCodes.Status404NotFound };

    public static ObjectResult Unprocessable(string error) => new(new { error }) { StatusCode = StatusCodes.Status422UnprocessableEntity };
}
