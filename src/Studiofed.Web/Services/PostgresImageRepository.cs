using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Studiofed.Web.Services;

public sealed class PostgresImageRepository(AppDbContext dbContext) : IImageRepository
{
    public async Task<ImagePost> AddAsync(ImagePost post, Func<Task>? queue = null, CancellationToken cancellationToken = default)
    {
        dbContext.ImagePosts.Add(post);
        await CustomEmojis.AttachAsync(dbContext, [post], cancellationToken);
        await using var transaction = await BeginAsync(cancellationToken);
        await (queue?.Invoke() ?? Task.CompletedTask);
        await SaveAsync(transaction, cancellationToken);
        return post;
    }

    // One transaction, as what's queued can lock deliveries that are still to go.
    private async Task<IDbContextTransaction?> BeginAsync(CancellationToken cancellationToken)
        => dbContext.Database.IsNpgsql() && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

    // Once the save starts it isn't cancelled: whether it went through would be unknown.
    private async Task SaveAsync(IDbContextTransaction? transaction, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await dbContext.SaveChangesAsync(CancellationToken.None);
        if (transaction is not null)
        {
            await transaction.CommitAsync(CancellationToken.None);
        }
    }

    // The post as it's stored now, which nobody else can change until the transaction ends. The post before its deliveries,
    // the order RemoteActorIds.MoveAsync takes them in, or the two could each wait for the other.
    private async Task<ImagePost?> HoldAsync(Guid id, CancellationToken cancellationToken)
    {
        if (dbContext.Database.IsNpgsql())
        {
            await dbContext.Database.ExecuteSqlAsync($"""SELECT 1 FROM "ImagePosts" WHERE "Id" = {id} FOR UPDATE""", cancellationToken);
        }

        return await FindAsync(id, cancellationToken);
    }

    // The row to change or remove. This context can have read it before it was held, so that's brought up to date.
    private async Task<ImagePost> TrackedAsync(Guid id, CancellationToken cancellationToken)
    {
        var stale = dbContext.ImagePosts.Local.FirstOrDefault(x => x.Id == id);
        if (stale is not null)
        {
            await dbContext.Entry(stale).ReloadAsync(cancellationToken);
            foreach (var media in stale.Media.ToList())
            {
                await dbContext.Entry(media).ReloadAsync(cancellationToken);
            }
        }

        return await dbContext.ImagePosts.Include(x => x.Media).FirstAsync(x => x.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyList<ImagePost>> ListPublicAsync(int limit, string? tag = null, DateTimeOffset? before = null, CancellationToken cancellationToken = default)
    {
        var query = dbContext.ImagePosts
            .AsNoTracking()
            .Include(x => x.Owner)
            .Include(x => x.Media.OrderBy(m => m.Position))
            .Where(x => x.Visibility == PostVisibility.Public);

        var normalizedTag = string.IsNullOrWhiteSpace(tag) ? string.Empty : PostTags.Clean(tag);
        if (normalizedTag.Length > 0)
        {
            query = query.Where(x => x.Tags.Contains(normalizedTag));
        }

        if (before is { } cursor)
        {
            query = query.Where(x => x.CreatedUtc < cursor);
        }

        var posts = await query
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
        await CustomEmojis.AttachAsync(dbContext, posts, cancellationToken);
        return posts;
    }

    public async Task<IReadOnlyList<ImagePost>> ListForUserAsync(string username, int limit, PostAudience audience = PostAudience.Anyone, DateTimeOffset? before = null, CancellationToken cancellationToken = default)
    {
        var query = dbContext.ImagePosts
            .AsNoTracking()
            .Include(x => x.Owner)
            .Include(x => x.Media.OrderBy(m => m.Position))
            .Where(x => x.Owner != null && x.Owner.Username.ToLower() == username.ToLower())
            .ListedFor(audience);

        if (before is { } cursor)
        {
            query = query.Where(x => x.CreatedUtc < cursor);
        }

        var posts = await query
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
        await CustomEmojis.AttachAsync(dbContext, posts, cancellationToken);
        return posts;
    }

    public async Task<ImagePost?> FindAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var post = await dbContext.ImagePosts
            .AsNoTracking()
            .Include(x => x.Owner)
            .Include(x => x.Media.OrderBy(m => m.Position))
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        await CustomEmojis.AttachAsync(dbContext, [post], cancellationToken);
        return post;
    }

    public async Task<ImagePost?> UpdateAsync(Guid id, Func<ImagePost, Task> edit, Func<ImagePost, Task>? queue = null, Func<Task>? first = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        await (first?.Invoke() ?? Task.CompletedTask);
        if (await HoldAsync(id, cancellationToken) is not { } post)
        {
            return null;
        }

        await edit(post);

        // Copied onto a tracked row rather than attaching the edited one, which has a detached Owner graph.
        var stored = await TrackedAsync(id, cancellationToken);
        stored.Caption = post.Caption;
        foreach (var media in stored.Media)
        {
            if (post.Media.FirstOrDefault(x => x.Id == media.Id) is { } edited)
            {
                media.AltText = edited.AltText;
            }
        }

        stored.Tags = [.. post.Tags];
        stored.Mentions = [.. post.Mentions];
        stored.Visibility = post.Visibility;
        stored.License = post.License;
        stored.SetSensitivity(post.Sensitive, post.ContentWarning);
        stored.UpdatedUtc = post.UpdatedUtc;
        await CustomEmojis.AttachAsync(dbContext, [post], cancellationToken);
        await (queue?.Invoke(post) ?? Task.CompletedTask);
        await SaveAsync(transaction, cancellationToken);
        return post;
    }

    public async Task<bool> DeleteAsync(Guid id, Func<ImagePost, Task>? queue = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        if (await HoldAsync(id, cancellationToken) is not { } post)
        {
            return false;
        }

        await (queue?.Invoke(post) ?? Task.CompletedTask);
        dbContext.LikeActivities.RemoveRange(dbContext.LikeActivities.Where(x => x.PostId == id));
        dbContext.AnnounceActivities.RemoveRange(dbContext.AnnounceActivities.Where(x => x.PostId == id));
        dbContext.Comments.RemoveRange(dbContext.Comments.Where(x => x.PostId == id));
        dbContext.ImagePosts.Remove(await TrackedAsync(id, cancellationToken));
        await SaveAsync(transaction, cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<PostMedia>> ListMissingExifAsync(int limit, CancellationToken cancellationToken = default)
        => await dbContext.PostMedia
            .AsNoTracking()
            .Where(x => x.Exif == null)
            // Suspended accounts' images too: a lifted suspension brings them back.
            .Join(dbContext.ImagePosts.IgnoreQueryFilters(), m => m.PostId, p => p.Id, (m, p) => new { Media = m, p.CreatedUtc })
            .OrderBy(x => x.CreatedUtc).ThenBy(x => x.Media.Position)
            .Select(x => x.Media)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public async Task SetExifAsync(Guid mediaId, PhotoExif exif, CancellationToken cancellationToken = default)
    {
        var stored = await dbContext.PostMedia.FirstOrDefaultAsync(x => x.Id == mediaId, cancellationToken);
        if (stored is not null)
        {
            stored.Exif = exif;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<(Guid? PreviousId, Guid? NextId)> FindAdjacentForOwnerAsync(ImagePost post, PostAudience audience, CancellationToken cancellationToken = default)
    {
        var stream = dbContext.ImagePosts
            .AsNoTracking()
            .Where(x => x.OwnerId == post.OwnerId && x.Id != post.Id)
            .ListedFor(audience);

        // Id breaks ties on CreatedUtc so posts with equal timestamps still step one at a time.
        var previousId = await stream
            .Where(x => x.CreatedUtc > post.CreatedUtc || (x.CreatedUtc == post.CreatedUtc && x.Id.CompareTo(post.Id) > 0))
            .OrderBy(x => x.CreatedUtc).ThenBy(x => x.Id)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var nextId = await stream
            .Where(x => x.CreatedUtc < post.CreatedUtc || (x.CreatedUtc == post.CreatedUtc && x.Id.CompareTo(post.Id) < 0))
            .OrderByDescending(x => x.CreatedUtc).ThenByDescending(x => x.Id)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return (previousId, nextId);
    }

    public async Task<IReadOnlyList<TagCount>> ListTrendingTagsAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken = default)
    {
        // Counted in memory over the newest posts in the window: posts carry at most 10 tags, and this keeps
        // the query to a plain column read that every provider (including the test one) can run.
        var tagLists = await dbContext.ImagePosts
            .AsNoTracking()
            .Where(x => x.Visibility == PostVisibility.Public && x.CreatedUtc >= since)
            .OrderByDescending(x => x.CreatedUtc)
            .Take(TrendingScanLimit)
            .Select(x => x.Tags)
            .ToListAsync(cancellationToken);

        return tagLists
            .SelectMany(tags => tags)
            .GroupBy(tag => tag, StringComparer.Ordinal)
            .Select(g => new TagCount(g.Key, g.Count()))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Tag, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    private const int TrendingScanLimit = 2000;
}

