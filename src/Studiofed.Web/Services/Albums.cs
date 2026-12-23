using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>What a client sends to create or change an album; a null field is left as it is on a change.</summary>
public sealed record AlbumInput(string? Title, string? Description, string? Kind, IReadOnlyList<string>? Tags);

/// <summary>An album as one viewer sees it: how many of its posts they can see, and the first of them.</summary>
public sealed record AlbumView(Album Album, int PostCount, ImagePost? Cover);

/// <summary>
/// Albums of an account's own posts, filled by hand or by tags (<see cref="AlbumKind"/>). Every read is for one
/// viewer: posts they can't see aren't listed or counted, so an album never shows more than the profile does.
/// </summary>
public sealed class Albums(AppDbContext db, IOptions<AlbumOptions> options)
{
    /// <summary>The owner's albums, newest first. Albums with nothing this viewer can see are left out unless asked for.</summary>
    public async Task<IReadOnlyList<AlbumView>> ListAsync(Guid ownerId, PostAudience audience, bool includeEmpty, CancellationToken cancellationToken = default)
    {
        var albums = await db.Albums.AsNoTracking()
            .Include(x => x.Owner)
            .Where(x => x.OwnerId == ownerId)
            .OrderByDescending(x => x.CreatedUtc)
            .ToListAsync(cancellationToken);
        var views = new List<AlbumView>();
        foreach (var album in albums)
        {
            var view = await ViewAsync(album, audience, cancellationToken);
            if (includeEmpty || view.PostCount > 0)
            {
                views.Add(view);
            }
        }

        return views;
    }

    public Task<Album?> FindAsync(Guid id, CancellationToken cancellationToken = default)
        => db.Albums.Include(x => x.Owner).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<AlbumView> ViewAsync(Album album, PostAudience audience, CancellationToken cancellationToken = default)
    {
        if (album.Kind == AlbumKind.Tags)
        {
            var posts = Tagged(album, audience);
            var count = await posts.CountAsync(cancellationToken);
            var coverId = await posts.OrderByDescending(x => x.CreatedUtc).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
            return new AlbumView(album, count, await LoadAsync(coverId, cancellationToken));
        }

        var items = Placed(album, audience);
        var total = await items.CountAsync(cancellationToken);
        var first = await items.OrderBy(x => x.Position).Select(x => (Guid?)x.PostId).FirstOrDefaultAsync(cancellationToken);
        return new AlbumView(album, total, await LoadAsync(first, cancellationToken));
    }

    /// <summary>
    /// A page of the album's posts that this viewer can see. Tag albums run newest first and page with
    /// <paramref name="before"/>; hand-filled ones run in the owner's order and page with <paramref name="after"/>,
    /// a position the returned positions give.
    /// </summary>
    public async Task<(IReadOnlyList<ImagePost> Posts, IReadOnlyDictionary<Guid, int> Positions)> PostsAsync(
        Album album, PostAudience audience, int limit, DateTimeOffset? before, int? after, CancellationToken cancellationToken = default)
    {
        if (album.Kind == AlbumKind.Tags)
        {
            IQueryable<ImagePost> query = Tagged(album, audience).Include(x => x.Owner).Include(x => x.Media.OrderBy(m => m.Position));
            if (before is { } cursor)
            {
                query = query.Where(x => x.CreatedUtc < cursor);
            }

            var posts = await query.OrderByDescending(x => x.CreatedUtc).Take(limit).ToListAsync(cancellationToken);
            await CustomEmojis.AttachAsync(db, posts, cancellationToken);
            return (posts, new Dictionary<Guid, int>());
        }

        var items = Placed(album, audience);
        if (after is { } position)
        {
            items = items.Where(x => x.Position > position);
        }

        var page = await items.OrderBy(x => x.Position).Take(limit).Select(x => new { x.PostId, x.Position }).ToListAsync(cancellationToken);
        var ids = page.Select(x => x.PostId).ToList();
        var loaded = await db.ImagePosts.AsNoTracking()
            .Include(x => x.Owner)
            .Include(x => x.Media.OrderBy(m => m.Position))
            .Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        await CustomEmojis.AttachAsync(db, loaded.Values, cancellationToken);
        return ([.. page.Where(x => loaded.ContainsKey(x.PostId)).Select(x => loaded[x.PostId])], page.ToDictionary(x => x.PostId, x => x.Position));
    }

    public async Task<(Album? Album, string? Error)> CreateAsync(Guid ownerId, AlbumInput input, CancellationToken cancellationToken = default)
    {
        if (!TryParseKind(input.Kind, out var kind))
        {
            return (null, "kind must be manual or tags.");
        }

        var album = new Album { OwnerId = ownerId, Kind = kind };
        if (Apply(album, input) is { } error)
        {
            return (null, error);
        }

        db.Albums.Add(album);
        await db.SaveChangesAsync(cancellationToken);
        return (album, null);
    }

    /// <summary>Changes the title, description or (for a tag album) tags. An album keeps the kind it was made with.</summary>
    public async Task<string?> UpdateAsync(Album album, AlbumInput input, CancellationToken cancellationToken = default)
    {
        if (input.Kind is not null && (!TryParseKind(input.Kind, out var kind) || kind != album.Kind))
        {
            return "An album's kind can't be changed.";
        }

        if (Apply(album, input) is { } error)
        {
            return error;
        }

        album.UpdatedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task DeleteAsync(Album album, CancellationToken cancellationToken = default)
    {
        db.Albums.Remove(album);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Adds one of the owner's own posts to the end of a hand-filled album. Adding it again changes nothing.</summary>
    public async Task<string?> AddAsync(Album album, Guid postId, CancellationToken cancellationToken = default)
    {
        if (album.Kind != AlbumKind.Manual)
        {
            return "Posts join a tag album by carrying its tags.";
        }

        if (!await db.ImagePosts.AnyAsync(x => x.Id == postId && x.OwnerId == album.OwnerId, cancellationToken))
        {
            return "Only your own posts can go in your albums.";
        }

        var items = db.AlbumItems.Where(x => x.AlbumId == album.Id);
        if (await items.AnyAsync(x => x.PostId == postId, cancellationToken))
        {
            return null;
        }

        if (await items.CountAsync(cancellationToken) >= options.Value.MaxPosts)
        {
            return $"An album can hold at most {options.Value.MaxPosts} posts.";
        }

        var last = await items.MaxAsync(x => (int?)x.Position, cancellationToken) ?? -1;
        db.AlbumItems.Add(new AlbumItem { AlbumId = album.Id, PostId = postId, Position = last + 1 });
        album.UpdatedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task RemoveAsync(Album album, Guid postId, CancellationToken cancellationToken = default)
    {
        var item = await db.AlbumItems.FirstOrDefaultAsync(x => x.AlbumId == album.Id && x.PostId == postId, cancellationToken);
        if (item is not null)
        {
            db.AlbumItems.Remove(item);
            album.UpdatedUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Puts a hand-filled album's posts in the given order, which must name each of its posts once.</summary>
    public async Task<string?> ReorderAsync(Album album, IReadOnlyList<Guid>? postIds, CancellationToken cancellationToken = default)
    {
        if (album.Kind != AlbumKind.Manual)
        {
            return "A tag album runs newest first.";
        }

        var items = await db.AlbumItems.Where(x => x.AlbumId == album.Id).ToListAsync(cancellationToken);
        var order = postIds ?? [];
        if (order.Count != items.Count || order.Distinct().Count() != order.Count || !items.All(x => order.Contains(x.PostId)))
        {
            return "postIds must list each post in the album once.";
        }

        var byPost = items.ToDictionary(x => x.PostId);
        for (var i = 0; i < order.Count; i++)
        {
            byPost[order[i]].Position = i;
        }

        album.UpdatedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>The owner's hand-filled albums, each saying whether it holds the post: for "add to album".</summary>
    public async Task<IReadOnlyList<(Album Album, bool Contains)>> ManualForPostAsync(Guid ownerId, Guid postId, CancellationToken cancellationToken = default)
    {
        var albums = await db.Albums.AsNoTracking()
            .Where(x => x.OwnerId == ownerId && x.Kind == AlbumKind.Manual)
            .OrderBy(x => x.Title)
            .ToListAsync(cancellationToken);
        var holding = await db.AlbumItems
            .Where(x => x.PostId == postId)
            .Select(x => x.AlbumId)
            .ToListAsync(cancellationToken);
        return [.. albums.Select(x => (x, holding.Contains(x.Id)))];
    }

    private IQueryable<ImagePost> Visible(Album album, PostAudience audience)
        => db.ImagePosts.AsNoTracking().Where(x => x.OwnerId == album.OwnerId).ListedFor(audience);

    // Each tag narrows the posts: a post must carry all of them.
    private IQueryable<ImagePost> Tagged(Album album, PostAudience audience)
    {
        var posts = Visible(album, audience);
        foreach (var tag in album.Tags)
        {
            posts = posts.Where(x => x.Tags.Contains(tag));
        }

        return posts;
    }

    private IQueryable<AlbumItem> Placed(Album album, PostAudience audience)
    {
        var visible = Visible(album, audience).Select(x => x.Id);
        return db.AlbumItems.AsNoTracking().Where(x => x.AlbumId == album.Id && visible.Contains(x.PostId));
    }

    private async Task<ImagePost?> LoadAsync(Guid? postId, CancellationToken cancellationToken)
    {
        var post = postId is null
            ? null
            : await db.ImagePosts.AsNoTracking()
                .Include(x => x.Owner)
                .Include(x => x.Media.OrderBy(m => m.Position))
                .FirstOrDefaultAsync(x => x.Id == postId, cancellationToken);
        await CustomEmojis.AttachAsync(db, [post], cancellationToken);
        return post;
    }

    private static string? Apply(Album album, AlbumInput input)
    {
        if (input.Title is not null || string.IsNullOrEmpty(album.Title))
        {
            var title = (input.Title ?? string.Empty).Trim();
            if (title.Length == 0)
            {
                return "title is required.";
            }

            if (title.Length > AlbumLimits.MaxTitleLength)
            {
                return $"title must be at most {AlbumLimits.MaxTitleLength} characters.";
            }

            album.Title = title;
        }

        if (input.Description is not null)
        {
            var description = input.Description.Trim();
            if (description.Length > AlbumLimits.MaxDescriptionLength)
            {
                return $"description must be at most {AlbumLimits.MaxDescriptionLength} characters.";
            }

            album.Description = description;
        }

        if (album.Kind == AlbumKind.Tags && (input.Tags is not null || album.Tags.Count == 0))
        {
            var tags = PostTags.Normalize(input.Tags);
            if (tags.Count == 0)
            {
                return "A tag album needs at least one tag.";
            }

            album.Tags = tags;
        }

        return null;
    }

    private static bool TryParseKind(string? value, out AlbumKind kind)
    {
        switch ((value ?? "manual").Trim().ToLowerInvariant())
        {
            case "manual": kind = AlbumKind.Manual; return true;
            case "tags": kind = AlbumKind.Tags; return true;
            default: kind = AlbumKind.Manual; return false;
        }
    }
}
