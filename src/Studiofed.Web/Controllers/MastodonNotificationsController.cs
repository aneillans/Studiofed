using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Mastodon's notifications (docs.joinmastodon.org/methods/notifications), made from what the website's activity
/// panel shows: follows and follow requests, and other people's likes, boosts and comments on the caller's posts. A
/// comment is a mention, whose status is the comment. Each notification's id is that of the follow, like, boost or
/// comment, so they can't be dismissed one by one: they go when what they're about does.
/// </summary>
[AppScopes(Read = AppScopes.Read)]
[ApiController]
public sealed class MastodonNotificationsController(
    AppDbContext db,
    IAuthService authService,
    MastodonEntities entities,
    MastodonLookup lookup,
    PublicUrls urls) : ControllerBase
{
    private static readonly string[] Types = ["follow", "follow_request", "favourite", "reblog", "mention"];

    private sealed record Row(Guid Id, string Type, DateTimeOffset At, AccountRef Account, StatusSource? Status);

    [HttpGet("/api/v1/notifications")]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var asked = Request.Query["types[]"].Concat(Request.Query["types"]).OfType<string>().ToHashSet();
        var excluded = Request.Query["exclude_types[]"].Concat(Request.Query["exclude_types"]).OfType<string>().ToHashSet();
        var types = Types.Where(t => (asked.Count == 0 || asked.Contains(t)) && !excluded.Contains(t)).ToHashSet();

        var page = await MastodonPage.ReadAsync(Request, id => TimeAsync(viewer.Id, id, cancellationToken));
        var rows = await RowsAsync(viewer.Id, types, page.Limit, page.Before, id: null, cancellationToken);
        rows = [.. page.Newer(rows, x => x.At)];
        MastodonPage.SetLink(Request, urls, [.. rows.Select(x => x.Id.ToString())]);
        return Ok(await ToEntitiesAsync(rows, viewer.Id, cancellationToken));
    }

    [HttpGet("/api/v1/notifications/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var rows = await RowsAsync(viewer.Id, [.. Types], 1, null, id, cancellationToken);
        return rows.Count == 0 ? MastodonErrors.NotFound() : Ok((await ToEntitiesAsync(rows, viewer.Id, cancellationToken))[0]);
    }

    // The newest notifications of these types, before a time, or just the one with this id.
    private async Task<List<Row>> RowsAsync(Guid viewerId, HashSet<string> types, int limit, DateTimeOffset? before, Guid? id, CancellationToken cancellationToken)
    {
        var rows = new List<Row>();
        if (types.Contains("follow") || types.Contains("follow_request"))
        {
            var follows = await db.FollowRequests.AsNoTracking().Include(x => x.FollowerUser)
                .Where(x => x.LocalUserId == viewerId && !x.Rejected && (before == null || x.CreatedUtc < before) && (id == null || x.Id == id))
                .Where(x => (types.Contains("follow") && x.Approved) || (types.Contains("follow_request") && !x.Approved))
                .OrderByDescending(x => x.CreatedUtc).Take(limit).ToListAsync(cancellationToken);
            rows.AddRange(follows.Where(x => x.FollowerUser is not null || x.RemoteActorId.Length > 0)
                .Select(x => new Row(x.Id, x.Approved ? "follow" : "follow_request", x.CreatedUtc, Author(x.FollowerUser, x.RemoteActorId), null)));
        }

        if (types.Contains("favourite"))
        {
            var liked = await db.LikeActivities.AsNoTracking().Include(x => x.LocalUser)
                .Include(x => x.Post!).ThenInclude(p => p.Owner)
                .Include(x => x.Post!).ThenInclude(p => p.Media.OrderBy(m => m.Position))
                .Where(x => x.Post!.OwnerId == viewerId && x.LocalUserId != viewerId && (before == null || x.CreatedUtc < before) && (id == null || x.Id == id))
                .OrderByDescending(x => x.CreatedUtc).Take(limit).ToListAsync(cancellationToken);
            rows.AddRange(liked.Where(x => x.LocalUser is not null || !string.IsNullOrEmpty(x.RemoteActorId))
                .Select(x => new Row(x.Id, "favourite", x.CreatedUtc, Author(x.LocalUser, x.RemoteActorId), new StatusSource(x.Post))));
        }

        if (types.Contains("reblog"))
        {
            var boosted = await db.AnnounceActivities.AsNoTracking().Include(x => x.LocalUser)
                .Include(x => x.Post!).ThenInclude(p => p.Owner)
                .Include(x => x.Post!).ThenInclude(p => p.Media.OrderBy(m => m.Position))
                .Where(x => x.Post!.OwnerId == viewerId && x.LocalUserId != viewerId && (before == null || x.CreatedUtc < before) && (id == null || x.Id == id))
                .OrderByDescending(x => x.CreatedUtc).Take(limit).ToListAsync(cancellationToken);
            rows.AddRange(boosted.Where(x => x.LocalUser is not null || !string.IsNullOrEmpty(x.RemoteActorId))
                .Select(x => new Row(x.Id, "reblog", x.CreatedUtc, Author(x.LocalUser, x.RemoteActorId), new StatusSource(x.Post))));
        }

        if (types.Contains("mention"))
        {
            // Replies to the viewer's posts, and comments addressed to them (by mention, or directly).
            var replies = await lookup.Comments()
                .Where(x => ((x.PostId != null && x.Post!.OwnerId == viewerId) || x.AddressedUserIds.Contains(viewerId))
                    && x.LocalUserId != viewerId && (before == null || x.CreatedUtc < before) && (id == null || x.Id == id))
                .OrderByDescending(x => x.CreatedUtc).Take(limit).ToListAsync(cancellationToken);
            rows.AddRange(replies.Where(x => x.LocalUser is not null || !string.IsNullOrEmpty(x.RemoteActorId))
                .Select(x => new Row(x.Id, "mention", x.CreatedUtc, Author(x.LocalUser, x.RemoteActorId), new StatusSource(Comment: x))));
        }

        return [.. rows.OrderByDescending(x => x.At).Take(limit)];
    }

    private static AccountRef Author(LocalUser? local, string? remoteActorId) => local is not null ? new AccountRef(local) : new AccountRef(Uri: remoteActorId);

    private async Task<DateTimeOffset?> TimeAsync(Guid viewerId, Guid id, CancellationToken cancellationToken)
        => (await RowsAsync(viewerId, [.. Types], 1, null, id, cancellationToken)).FirstOrDefault()?.At;

    private async Task<List<object>> ToEntitiesAsync(List<Row> rows, Guid viewerId, CancellationToken cancellationToken)
    {
        var accounts = await entities.AccountsAsync(Request, [.. rows.Select(x => x.Account)], cancellationToken);
        var withStatus = rows.Where(x => x.Status is not null).ToList();
        var statuses = await entities.StatusesAsync(Request, [.. withStatus.Select(x => x.Status!)], viewerId, cancellationToken);
        var statusOf = withStatus.Select((x, i) => (x.Id, Status: statuses[i])).ToDictionary(x => x.Id, x => x.Status);
        return [.. rows.Select((x, i) => (object)new
        {
            id = x.Id.ToString(),
            type = x.Type,
            created_at = MastodonEntities.Time(x.At),
            group_key = $"ungrouped-{x.Id}",
            account = accounts[i],
            status = statusOf.GetValueOrDefault(x.Id)
        })];
    }
}
