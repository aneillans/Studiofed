using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>
/// Images uploaded ahead of a post, as Mastodon apps upload them (see <see cref="PendingMedia"/>). Each is checked and
/// converted as a post's images are, and kept until a post takes it or it's a day old, when
/// <see cref="MediaUploadCleanupService"/> removes it. Someone can hold at most
/// <see cref="MaxPending"/> at once.
/// </summary>
public sealed class MediaUploads(AppDbContext db, IMediaStorage storage, IOptions<PostOptions> postOptions, ILogger<MediaUploads> logger, IImageProcessor? imageProcessor = null)
{
    public const int MaxPending = 20;
    public const string KeyPrefix = "pending/";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(1);

    // Left alone a while longer, for a post that opened its uploads just before they expired.
    private static readonly TimeSpan Grace = TimeSpan.FromHours(1);
    private const int BatchSize = 100;

    /// <summary>Keeps an upload for <paramref name="userId"/>. Answers it, or why it was refused.</summary>
    public async Task<(PendingMedia? Media, string? Error)> UploadAsync(Guid userId, IFormFile file, string? description, CancellationToken cancellationToken = default)
    {
        if (file.Length <= 0)
        {
            return (null, "The file is empty.");
        }

        if (ApiImagesController.ValidateText(null, description) is { } descriptionError)
        {
            return (null, descriptionError);
        }

        var since = DateTimeOffset.UtcNow - Lifetime;
        if (await db.PendingMedia.CountAsync(x => x.LocalUserId == userId && x.PostedUtc == null && x.CreatedUtc > since, cancellationToken) >= MaxPending)
        {
            return (null, $"You have {MaxPending} uploads waiting to be posted. Post or remove some first.");
        }

        var (prepared, contentType, error) = await ApiImagesController.PrepareImageAsync(file, imageProcessor, postOptions.Value, cancellationToken);
        if (error is not null)
        {
            return (null, error);
        }

        using var buffer = new MemoryStream();
        await prepared!.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        contentType ??= string.IsNullOrWhiteSpace(prepared.ContentType) ? "application/octet-stream" : prepared.ContentType;
        var media = new PendingMedia
        {
            LocalUserId = userId,
            ContentType = contentType,
            FileName = Path.GetFileName(prepared.FileName) is { Length: > 0 and <= 255 } name ? name : "upload",
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim()
        };
        media.ObjectKey = $"{KeyPrefix}{media.Id:N}{ImageFormats.Extension(contentType)}";
        if (imageProcessor is not null)
        {
            (media.Width, media.Height) = imageProcessor.ReadDimensions(new MemoryStream(bytes)) is { } size ? (size.Width, size.Height) : ((int?)null, (int?)null);
            using (await LargeImages.EnterAsync(imageProcessor, bytes, LargeImages.RequestPatience, cancellationToken))
            {
                media.BlurHash = imageProcessor.ComputeBlurHash(new MemoryStream(bytes));
            }

            if (media.BlurHash is null)
            {
                return (null, UnreadableImageException.MessageFor(media.FileName));
            }
        }

        await storage.SaveObjectAsync(media.ObjectKey, bytes, contentType, cancellationToken);
        db.PendingMedia.Add(media);
        await db.SaveChangesAsync(cancellationToken);
        return (media, null);
    }

    /// <summary>One of <paramref name="userId"/>'s uploads still waiting to be posted, or null.</summary>
    public Task<PendingMedia?> FindAsync(Guid userId, Guid id, CancellationToken cancellationToken = default)
    {
        var since = DateTimeOffset.UtcNow - Lifetime;
        return db.PendingMedia.FirstOrDefaultAsync(x => x.Id == id && x.LocalUserId == userId && x.PostedUtc == null && x.CreatedUtc > since, cancellationToken);
    }

    /// <summary>Any waiting upload by its id alone, for its owner's app to show it before it's posted.</summary>
    public Task<PendingMedia?> FindAnyAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var since = DateTimeOffset.UtcNow - Lifetime;
        return db.PendingMedia.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.PostedUtc == null && x.CreatedUtc > since, cancellationToken);
    }

    /// <summary>Changes an upload's alt text. False when it's too long.</summary>
    public async Task<bool> DescribeAsync(PendingMedia media, string? description, CancellationToken cancellationToken = default)
    {
        if (ApiImagesController.ValidateText(null, description) is not null)
        {
            return false;
        }

        media.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The uploads with these ids, in that order, as new images for a post. Null when any isn't one of
    /// <paramref name="userId"/>'s waiting uploads.
    /// </summary>
    public async Task<List<(PendingMedia Media, NewMedia Image)>?> OpenAsync(Guid userId, IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default)
    {
        var since = DateTimeOffset.UtcNow - Lifetime;
        var found = await db.PendingMedia.Where(x => ids.Contains(x.Id) && x.LocalUserId == userId && x.PostedUtc == null && x.CreatedUtc > since).ToDictionaryAsync(x => x.Id, cancellationToken);
        if (ids.Distinct().Count() != ids.Count || ids.Any(id => !found.ContainsKey(id)))
        {
            return null;
        }

        var opened = new List<(PendingMedia, NewMedia)>();
        foreach (var media in ids.Select(id => found[id]))
        {
            using var stored = await storage.OpenReadAsync(media.ObjectKey, cancellationToken);
            if (stored is null)
            {
                return null;
            }

            var buffer = new MemoryStream();
            await stored.Content.CopyToAsync(buffer, cancellationToken);
            buffer.Position = 0;
            var file = new FormFile(buffer, 0, buffer.Length, "file", media.FileName) { Headers = new HeaderDictionary(), ContentType = media.ContentType };
            opened.Add((media, new NewMedia(file, media.Description, media.Width, media.Height, media.BlurHash, imageProcessor is null ? null : media.ContentType)));
        }

        return opened;
    }

    /// <summary>
    /// Marks uploads as taken by a post, for the save that makes it. Saving fails with a
    /// <see cref="DbUpdateConcurrencyException"/> if another post has taken one. Once that's saved, they go with
    /// <see cref="RemoveTakenAsync"/>.
    /// </summary>
    public static void Take(IEnumerable<PendingMedia> media)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var item in media)
        {
            item.PostedUtc = now;
        }
    }

    /// <summary>Removes uploads a post has taken. The post is made, so a failure only leaves them to expire.</summary>
    public async Task RemoveTakenAsync(IEnumerable<PendingMedia> media)
    {
        try
        {
            await RemoveAsync(media, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't remove the uploads a post has taken. They go once they expire.");
        }
    }

    /// <summary>Removes uploads and their files.</summary>
    public async Task RemoveAsync(IEnumerable<PendingMedia> media, CancellationToken cancellationToken = default)
    {
        var list = media.ToList();
        db.PendingMedia.RemoveRange(list);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var item in list)
        {
            await DeleteFileAsync(item.ObjectKey);
        }
    }

    /// <summary>
    /// Removes everyone's expired uploads, each file before its row, so one whose file can't be deleted is tried again
    /// next time. Returns how many went.
    /// </summary>
    public async Task<int> RemoveExpiredAsync(CancellationToken cancellationToken = default)
    {
        var before = DateTimeOffset.UtcNow - Lifetime - Grace;
        var removed = 0;
        Guid? after = null;
        while (true)
        {
            var batch = await db.PendingMedia.IgnoreQueryFilters()
                .Where(x => x.CreatedUtc <= before && (after == null || x.Id.CompareTo(after.Value) > 0))
                .OrderBy(x => x.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (batch.Count == 0)
            {
                return removed;
            }

            after = batch[^1].Id;
            var gone = new List<PendingMedia>();
            foreach (var item in batch)
            {
                if (await DeleteFileAsync(item.ObjectKey))
                {
                    gone.Add(item);
                }
            }

            db.PendingMedia.RemoveRange(gone);
            await db.SaveChangesAsync(cancellationToken);
            removed += gone.Count;
        }
    }

    // A file that's already gone counts as deleted: S3 answers the same.
    private async Task<bool> DeleteFileAsync(string objectKey)
    {
        try
        {
            await storage.DeleteAsync(objectKey, CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't delete the unposted upload {ObjectKey}.", objectKey);
            return false;
        }
    }
}

/// <summary>Removes uploads nobody posted, hourly, on one replica.</summary>
public sealed class MediaUploadCleanupService(IServiceScopeFactory scopeFactory, IClusterLock clusterLock, ILogger<MediaUploadCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await using var held = await clusterLock.TryAcquireAsync("media-upload-cleanup", stoppingToken);
                if (held is null)
                {
                    continue;
                }

                using var scope = scopeFactory.CreateScope();
                var removed = await scope.ServiceProvider.GetRequiredService<MediaUploads>().RemoveExpiredAsync(stoppingToken);
                if (removed > 0)
                {
                    logger.LogInformation("Removed {Count} uploads that were never posted", removed);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Upload cleanup failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
