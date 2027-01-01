using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// Finds what the Mastodon API's ids name: posts here, remote posts and comments (statuses), and local users and
/// remote actors (accounts), each only when the viewer may see it.
/// </summary>
public sealed class MastodonLookup(AppDbContext db, IImageRepository images, IFollows follows)
{
    /// <summary>
    /// The post, remote post or comment with this id, if <paramref name="viewer"/> may read it. Remote posts, and
    /// comments on them, only when <paramref name="remoteAllowed"/>. <paramref name="undoing"/> is for taking back what the viewer did: see
    /// <see cref="ApiRemotePostsController.VisibleTo"/>.
    /// </summary>
    public async Task<StatusSource?> FindStatusAsync(Guid id, AuthUser? viewer, bool remoteAllowed, bool undoing = false, CancellationToken cancellationToken = default)
    {
        if (await images.FindAsync(id, cancellationToken) is { } post)
        {
            return await CanOpenAsync(post, viewer, cancellationToken) ? new StatusSource(post) : null;
        }

        if (remoteAllowed && await ApiRemotePostsController.VisibleTo(db, viewer?.Id, followedOnly: false, undoing).FirstOrDefaultAsync(x => x.Id == id, cancellationToken) is { } remote)
        {
            return new StatusSource(RemotePost: remote);
        }

        var comment = await Comments().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        return comment is not null && await CanReadAsync(comment, viewer, remoteAllowed, undoing, cancellationToken) ? new StatusSource(Comment: comment) : null;
    }

    /// <summary>Comments with what a status needs: their post (and its owner and author) and their local author.</summary>
    public IQueryable<Comment> Comments() => db.Comments.AsNoTracking()
        .Include(x => x.LocalUser)
        .Include(x => x.Post).ThenInclude(p => p!.Owner)
        .Include(x => x.RemotePost).ThenInclude(p => p!.RemoteActor);

    public async Task<bool> CanOpenAsync(ImagePost post, AuthUser? viewer, CancellationToken cancellationToken)
        => post.Visibility.IsLinkReadable() || post.Visibility.CanOpen(await follows.AudienceAsync(post.OwnerId, viewer?.Id, cancellationToken));

    // The post must be one the viewer can open, and the comment one they can read (see CommentAudience).
    private async Task<bool> CanReadAsync(Comment comment, AuthUser? viewer, bool remoteAllowed, bool undoing, CancellationToken cancellationToken)
        => (comment.Post is { } post
               ? await CanOpenAsync(post, viewer, cancellationToken)
               : remoteAllowed && comment.RemotePostId is { } remoteId
                 && await ApiRemotePostsController.VisibleTo(db, viewer?.Id, followedOnly: false, undoing).AnyAsync(x => x.Id == remoteId, cancellationToken))
           && (comment.IsOpen() || await db.Comments.Where(x => x.Id == comment.Id).ReadableBy(db, viewer?.Id).AnyAsync(cancellationToken));

    /// <summary>
    /// When the status or reblog with this id was placed in timelines, for paging by it: a post's creation, a remote
    /// post's publication, a comment's creation, or a boost's time.
    /// </summary>
    public async Task<DateTimeOffset?> StatusTimeAsync(Guid id, CancellationToken cancellationToken = default)
        => await db.ImagePosts.Where(x => x.Id == id).Select(x => (DateTimeOffset?)x.CreatedUtc).FirstOrDefaultAsync(cancellationToken)
           ?? await db.RemotePosts.Where(x => x.Id == id).Select(x => (DateTimeOffset?)x.PublishedUtc).FirstOrDefaultAsync(cancellationToken)
           ?? await db.Comments.Where(x => x.Id == id).Select(x => (DateTimeOffset?)x.CreatedUtc).FirstOrDefaultAsync(cancellationToken)
           ?? await db.AnnounceActivities.Where(x => x.Id == id).Select(x => (DateTimeOffset?)x.CreatedUtc).FirstOrDefaultAsync(cancellationToken)
           ?? await db.RemotePostBoosts.Where(x => x.Id == id).Select(x => (DateTimeOffset?)x.CreatedUtc).FirstOrDefaultAsync(cancellationToken)
           ?? await db.RemoteBoosts.Where(x => x.Id == id).Select(x => (DateTimeOffset?)x.BoostedUtc).FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The local user or remote actor with this id. Remote actors only when <paramref name="remoteAllowed"/>, and also by
    /// the id of a row that was merged into theirs: they come back with the one they have now.
    /// </summary>
    public async Task<(LocalUser? Local, RemoteActor? Remote)> FindAccountAsync(Guid id, bool remoteAllowed, CancellationToken cancellationToken = default)
    {
        var local = await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.DeletedUtc == null && x.SuspendedUtc == null, cancellationToken);
        if (local is not null)
        {
            return (local, null);
        }

        var remote = remoteAllowed
            ? await db.RemoteActors.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
                ?? await db.RemoteActorAliases.AsNoTracking().Where(x => x.Id == id).Select(x => x.RemoteActor).FirstOrDefaultAsync(cancellationToken)
            : null;
        if (remote is not null && await DomainBlocks.IsSuspendedAsync(db, remote.Domain, cancellationToken))
        {
            remote = null;
        }

        return (null, remote);
    }
}

/// <summary>
/// Mastodon's paging (docs.joinmastodon.org/api/guidelines/#pagination): <c>max_id</c> pages back, <c>since_id</c> and
/// <c>min_id</c> ask for what's newer, and the Link header names the next and previous pages. Ids here aren't in time
/// order, so each is turned into the time of what it names. An id that names nothing gives an empty page rather than
/// the first one again, so a client can't loop. <c>min_id</c> is treated as <c>since_id</c>: the newest page above it.
/// </summary>
public sealed record MastodonPage(int Limit, DateTimeOffset? Before, DateTimeOffset? After)
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 40;

    public static async Task<MastodonPage> ReadAsync(HttpRequest request, Func<Guid, Task<DateTimeOffset?>> timeOf, int defaultLimit = DefaultLimit, int maxLimit = MaxLimit)
    {
        var limit = int.TryParse(request.Query["limit"], out var asked) ? Math.Clamp(asked, 1, maxLimit) : defaultLimit;
        var before = await CursorAsync(request.Query["max_id"], timeOf, DateTimeOffset.MinValue);
        var after = await CursorAsync(request.Query["min_id"], timeOf, DateTimeOffset.MaxValue)
                    ?? await CursorAsync(request.Query["since_id"], timeOf, DateTimeOffset.MaxValue);
        return new MastodonPage(limit, before, after);
    }

    private static async Task<DateTimeOffset?> CursorAsync(StringValues value, Func<Guid, Task<DateTimeOffset?>> timeOf, DateTimeOffset unknown)
    {
        if (StringValues.IsNullOrEmpty(value))
        {
            return null;
        }

        return Guid.TryParse(value.ToString(), out var id) ? await timeOf(id) ?? unknown : unknown;
    }

    /// <summary>Only the items newer than <see cref="After"/>, when it's given.</summary>
    public IEnumerable<T> Newer<T>(IEnumerable<T> items, Func<T, DateTimeOffset> at) => After is { } after ? items.Where(x => at(x) > after) : items;

    /// <summary>Sets the Link header for a page whose items, newest first, have these ids.</summary>
    public static void SetLink(HttpRequest request, PublicUrls urls, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }

        var kept = request.Query.Where(x => x.Key is not ("max_id" or "min_id" or "since_id"))
            .SelectMany(x => x.Value.Select(v => $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(v ?? string.Empty)}"))
            .ToList();
        var path = urls.Absolute(request, request.Path);
        string Url(string key, string id) => $"{path}?{string.Join('&', kept.Append($"{key}={id}"))}";
        request.HttpContext.Response.Headers.Link = $"<{Url("max_id", ids[^1])}>; rel=\"next\", <{Url("min_id", ids[0])}>; rel=\"prev\"";
    }
}
