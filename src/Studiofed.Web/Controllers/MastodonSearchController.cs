using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Mastodon's search, tags and trends (docs.joinmastodon.org/methods/search, /tags, /trends). Accounts match by
/// username or display name, here and among stored remote actors; with <c>resolve</c>, a handle or profile URL is
/// looked up on its server. A hashtag matches as typed. A status matches only by its URL.
/// </summary>
[AppScopes(Read = AppScopes.Read)]
[ApiController]
public sealed class MastodonSearchController(
    AppDbContext db,
    IAuthService authService,
    IFollows follows,
    IImageRepository images,
    MastodonEntities entities,
    MastodonLookup lookup,
    PublicUrls urls,
    IOptions<FederationOptions>? options = null) : ControllerBase
{
    [HttpGet("/api/v2/search")]
    public async Task<IActionResult> Search(
        [FromQuery] string? q,
        [FromQuery] string? type = null,
        [FromQuery] bool resolve = false,
        [FromQuery] int limit = MastodonPage.DefaultLimit,
        [FromQuery] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var query = q?.Trim() ?? string.Empty;
        limit = Math.Clamp(limit, 1, MastodonPage.MaxLimit);
        offset = Math.Max(0, offset);
        if (query.Length == 0)
        {
            return Ok(new { accounts = Array.Empty<object>(), statuses = Array.Empty<object>(), hashtags = Array.Empty<object>() });
        }

        var accounts = type is null or "accounts"
            ? await entities.AccountsAsync(Request, await FindAccountsAsync(query, resolve && viewer is not null, remoteAllowed, limit, offset, cancellationToken), cancellationToken)
            : [];

        var statuses = new List<object>();
        if (type is null or "statuses" && offset == 0 && await FindStatusByUrlAsync(query, viewer, remoteAllowed, cancellationToken) is { } status)
        {
            statuses.Add(await entities.StatusAsync(Request, status, viewer?.Id, cancellationToken));
        }

        var tag = PostTags.Clean(query.TrimStart('#'));
        var hashtags = type is null or "hashtags" && offset == 0 && tag.Length > 0 && !query.Contains('@') && !query.Contains('/')
            ? [entities.Tag(Request, tag)]
            : Array.Empty<object>();

        return Ok(new { accounts, statuses, hashtags });
    }

    /// <summary>Mastodon's older account search, which some apps use to suggest mentions.</summary>
    [HttpGet("/api/v1/accounts/search")]
    public async Task<IActionResult> SearchAccounts(
        [FromQuery] string? q, [FromQuery] bool resolve = false, [FromQuery] int limit = MastodonPage.DefaultLimit, [FromQuery] int offset = 0, CancellationToken cancellationToken = default)
    {
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var query = q?.Trim() ?? string.Empty;
        return query.Length == 0
            ? Ok(Array.Empty<object>())
            : Ok(await entities.AccountsAsync(Request, await FindAccountsAsync(query, resolve && viewer is not null, remoteAllowed, Math.Clamp(limit, 1, MastodonPage.MaxLimit), Math.Max(0, offset), cancellationToken), cancellationToken));
    }

    [HttpGet("/api/v1/tags/{name}")]
    public IActionResult Tag(string name)
    {
        var tag = PostTags.Clean(name);
        return tag.Length == 0 ? MastodonErrors.NotFound() : Ok(entities.Tag(Request, tag));
    }

    /// <summary>The tags most used on public posts here in the last week, with today's use as their history.</summary>
    [HttpGet("/api/v1/trends/tags")]
    [HttpGet("/api/v1/trends")]
    public async Task<IActionResult> TrendingTags([FromQuery] int limit = 10, CancellationToken cancellationToken = default)
    {
        var tags = await images.ListTrendingTagsAsync(DateTimeOffset.UtcNow.AddDays(-7), Math.Clamp(limit, 1, 20), cancellationToken);
        var day = DateTimeOffset.UtcNow.Date;
        var dayStamp = new DateTimeOffset(day, TimeSpan.Zero).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Ok(tags.Select(t => new
        {
            name = t.Tag,
            url = urls.Absolute(Request, $"/explore?tag={Uri.EscapeDataString(t.Tag)}"),
            history = new[] { new { day = dayStamp, uses = t.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), accounts = t.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) } },
            following = false
        }));
    }

    private async Task<List<AccountRef>> FindAccountsAsync(string query, bool resolve, bool remoteAllowed, int limit, int offset, CancellationToken cancellationToken)
    {
        var found = new List<AccountRef>();
        var looksRemote = query.TrimStart('@').Contains('@') || Uri.TryCreate(query, UriKind.Absolute, out _);
        if (resolve && looksRemote && offset == 0 && await follows.ResolveAsync(query, Request, cancellationToken) is { } target
            && (target.Local is not null || remoteAllowed) && target.Local is not { DeletedUtc: not null } and not { SuspendedUtc: not null })
        {
            found.Add(new AccountRef(target.Local, target.Remote));
        }

        var parts = query.TrimStart('@').ToLowerInvariant().Split('@', 2);
        var name = parts[0];
        var domain = parts.Length > 1 ? parts[1] : null;
        if (name.Length == 0 || name.Contains('/'))
        {
            return found;
        }

        if (domain is null || urls.IsLocalHost(domain, Request))
        {
            var locals = await db.LocalUsers.AsNoTracking()
                .Where(x => x.DeletedUtc == null && x.SuspendedUtc == null)
                .Where(x => x.Username.ToLower().StartsWith(name) || (domain == null && x.DisplayName.ToLower().Contains(name)))
                .OrderBy(x => x.Username).Skip(offset).Take(limit).ToListAsync(cancellationToken);
            found.AddRange(locals.Select(x => new AccountRef(x)));
        }

        if (remoteAllowed)
        {
            var remotes = await db.RemoteActors.AsNoTracking()
                .Where(x => x.Username.ToLower().StartsWith(name) || (domain == null && x.DisplayName.ToLower().Contains(name)))
                .Where(x => domain == null || x.Domain.ToLower().StartsWith(domain))
                .Where(x => !db.BlockedDomains.Any(b => b.Severity == DomainBlockSeverity.Suspend && (x.Domain.ToLower() == b.Domain.ToLower() || x.Domain.ToLower().EndsWith("." + b.Domain.ToLower()))))
                .OrderBy(x => x.Username).ThenBy(x => x.Domain).Skip(offset).Take(limit).ToListAsync(cancellationToken);
            found.AddRange(remotes.Select(x => new AccountRef(Remote: x)));
        }

        return [.. found.DistinctBy(x => x.Local?.Id.ToString() ?? x.Remote!.Uri).Take(limit)];
    }

    // A post here by its page (/photo/{id}) or ActivityPub id (/posts/{id}), or a stored remote post by its id or page.
    private async Task<StatusSource?> FindStatusByUrlAsync(string query, AuthUser? viewer, bool remoteAllowed, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(query, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        if (urls.IsLocalHost(url.Host, Request))
        {
            var segments = url.AbsolutePath.Trim('/').Split('/');
            return segments is ["photo" or "posts", var raw] && Guid.TryParse(raw, out var id)
                ? await lookup.FindStatusAsync(id, viewer, remoteAllowed, cancellationToken: cancellationToken)
                : null;
        }

        if (!remoteAllowed)
        {
            return null;
        }

        var remote = await ApiRemotePostsController.VisibleTo(db, viewer?.Id, followedOnly: false)
            .FirstOrDefaultAsync(x => x.Uri == query || x.Url == query, cancellationToken);
        if (remote is null)
        {
            return null;
        }

        await DomainBlocks.HideRejectedMediaAsync(db, [remote], cancellationToken);
        return new StatusSource(RemotePost: remote);
    }
}

/// <summary>
/// Mastodon endpoints for things Studiofed doesn't have (lists, filters, followed tags, bookmarks, mutes, blocks,
/// conversations, suggestions, scheduled posts, read markers), answered empty so apps that ask for them work.
/// </summary>
[AppScopes(Read = AppScopes.Read)]
[ApiController]
public sealed class MastodonEmptyController : ControllerBase
{
    [HttpGet("/api/v1/lists")]
    [HttpGet("/api/v1/filters")]
    [HttpGet("/api/v2/filters")]
    [HttpGet("/api/v1/followed_tags")]
    [HttpGet("/api/v1/trends/statuses")]
    [HttpGet("/api/v1/trends/links")]
    [HttpGet("/api/v1/conversations")]
    [HttpGet("/api/v1/bookmarks")]
    [HttpGet("/api/v1/mutes")]
    [HttpGet("/api/v1/blocks")]
    [HttpGet("/api/v1/domain_blocks")]
    [HttpGet("/api/v1/suggestions")]
    [HttpGet("/api/v2/suggestions")]
    [HttpGet("/api/v1/featured_tags")]
    [HttpGet("/api/v1/endorsements")]
    [HttpGet("/api/v1/scheduled_statuses")]
    public IActionResult EmptyList() => Ok(Array.Empty<object>());

    /// <summary>No read positions are kept, so none are given.</summary>
    [HttpGet("/api/v1/markers")]
    public IActionResult Markers() => Ok(new { });
}
