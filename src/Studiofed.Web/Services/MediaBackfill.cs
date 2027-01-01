using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>Reads EXIF for images uploaded before it was recorded, from their stored originals.</summary>
public sealed class ExifBackfill(IImageRepository images, IMediaStorage storage, IImageMetadataReader reader)
{
    private const int BatchSize = 20;

    /// <summary>Processes every image not yet checked and returns how many it checked.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var checkedCount = 0;
        while (true)
        {
            var batch = await images.ListMissingExifAsync(BatchSize, cancellationToken);
            if (batch.Count == 0)
            {
                return checkedCount;
            }

            foreach (var image in batch)
            {
                PhotoExif exif;
                using (var media = await storage.OpenReadAsync(image.ObjectKey, cancellationToken))
                {
                    // A missing original has nothing to read; record that so it isn't retried forever.
                    exif = media is null ? PhotoExif.Empty : reader.Read(media.Content);
                }

                await images.SetExifAsync(image.Id, exif, cancellationToken);
                checkedCount++;
            }
        }
    }
}

/// <summary>
/// Computes BlurHashes for images stored without one: uploads from before they were computed, and imports whose
/// source had none. Images that can't be decoded are passed over (and tried again at the next start).
/// </summary>
public sealed class BlurHashBackfill(AppDbContext db, IMediaStorage storage, IImageProcessor processor)
{
    private const int BatchSize = 20;

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var filled = 0;
        Guid? after = null;
        while (true)
        {
            var batch = await db.PostMedia
                .Where(x => x.BlurHash == null && (after == null || x.Id.CompareTo(after.Value) > 0))
                .OrderBy(x => x.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (batch.Count == 0)
            {
                return filled;
            }

            foreach (var image in batch)
            {
                using var media = await storage.OpenReadAsync(image.ObjectKey, cancellationToken);
                if (media is null)
                {
                    continue;
                }

                // libvips reads from a seekable copy; originals are at most Posts:MaxFileBytes.
                using var buffer = new MemoryStream();
                await media.Content.CopyToAsync(buffer, cancellationToken);
                buffer.Position = 0;
                using var turn = await LargeImages.EnterAsync(processor, buffer, patience: null, cancellationToken);
                if (processor.ComputeBlurHash(buffer) is { } hash)
                {
                    image.BlurHash = hash;
                    filled++;
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            after = batch[^1].Id;
        }
    }
}

/// <summary>Fills in EXIF and BlurHashes for stored images missing them, once at startup, on one replica.</summary>
public sealed class MediaBackfillService(IServiceScopeFactory scopeFactory, IClusterLock clusterLock, ILogger<MediaBackfillService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // One replica reads them; the others find the lock taken and leave it.
            await using var held = await clusterLock.TryAcquireAsync("media-backfill", stoppingToken);
            if (held is null)
            {
                return;
            }

            using var scope = scopeFactory.CreateScope();
            var exif = await scope.ServiceProvider.GetRequiredService<ExifBackfill>().RunAsync(stoppingToken);
            if (exif > 0)
            {
                logger.LogInformation("Read EXIF metadata for {Count} existing images", exif);
            }

            var hashes = await scope.ServiceProvider.GetRequiredService<BlurHashBackfill>().RunAsync(stoppingToken);
            if (hashes > 0)
            {
                logger.LogInformation("Computed blurhashes for {Count} existing images", hashes);
            }

            var avatars = await scope.ServiceProvider.GetRequiredService<AvatarBackfill>().RunAsync(stoppingToken);
            if (avatars > 0)
            {
                logger.LogInformation("Remade {Count} existing avatars as square pairs", avatars);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Storage or database trouble: the remaining images are picked up on the next start.
            logger.LogError(ex, "Media backfill stopped");
        }
    }
}
