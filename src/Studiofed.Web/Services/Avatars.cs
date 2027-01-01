using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;

namespace Studiofed.Web.Services;

/// <summary>
/// Profile pictures are kept as two square WebPs, cropped from the centre: <see cref="Size"/> a side (as Mastodon keeps
/// 400×400 ones) for the profile header and other servers, and <see cref="SmallSize"/> for the 30 to 56 pixel avatars
/// beside posts, comments and names. An animated picture stays animated.
/// </summary>
public static class Avatars
{
    public const int Size = 400;
    public const int SmallSize = 200;

    private const string Suffix = ".av.webp";
    private const string SmallSuffix = ".av-small.webp";

    public sealed record Pictures(byte[] Large, byte[] Small);

    /// <summary>Makes both pictures, or null when the image can't be read. <paramref name="patience"/>: see <see cref="LargeImages"/>.</summary>
    public static async Task<Pictures?> CreateAsync(IImageProcessor processor, byte[] image, TimeSpan? patience, CancellationToken cancellationToken)
    {
        using var turn = await LargeImages.EnterAsync(processor, image, patience, cancellationToken);
        return processor.CreateSquare(image, Size) is { } large && processor.CreateSquare(image, SmallSize) is { } small
            ? new Pictures(large, small)
            : null;
    }

    /// <summary>Stores both pictures and returns the key to keep on the account.</summary>
    public static async Task<string> SaveAsync(IMediaStorage storage, Pictures pictures, CancellationToken cancellationToken)
    {
        var key = $"{Guid.NewGuid():N}{Suffix}";
        await storage.SaveObjectAsync(SmallKey(key)!, pictures.Small, "image/webp", cancellationToken);
        await storage.SaveObjectAsync(key, pictures.Large, "image/webp", cancellationToken);
        return key;
    }

    /// <summary>Whether the stored avatar is already a pair of squares made this way.</summary>
    public static bool IsCurrent(string objectKey) => objectKey.EndsWith(Suffix, StringComparison.Ordinal);

    /// <summary>The small picture's key, or null for an avatar stored before there was one.</summary>
    public static string? SmallKey(string objectKey)
        => IsCurrent(objectKey) ? string.Concat(objectKey.AsSpan(0, objectKey.Length - Suffix.Length), SmallSuffix) : null;

    /// <summary>Deletes an avatar and its small copy.</summary>
    public static async Task DeleteAsync(IMediaStorage storage, string? objectKey, ILogger logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(objectKey))
        {
            return;
        }

        foreach (var key in new[] { objectKey, SmallKey(objectKey) })
        {
            if (key is null)
            {
                continue;
            }

            try
            {
                await storage.DeleteAsync(key, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not delete the replaced avatar {Key}", key);
            }
        }
    }
}

/// <summary>Remakes profile pictures stored in an older form (full size, or 400 wide without a small copy) as the current pair, and deletes the old file.</summary>
public sealed class AvatarBackfill(AppDbContext db, IMediaStorage storage, IImageProcessor processor, ILogger<AvatarBackfill> logger)
{
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var users = await db.LocalUsers.IgnoreQueryFilters()
            .Where(x => x.IconUrl != null && x.DeletedUtc == null)
            .ToListAsync(cancellationToken);
        var shrunk = 0;
        foreach (var user in users)
        {
            var key = MediaUrls.ExtractAvatarObjectKey(user.IconUrl);
            if (key is null || Avatars.IsCurrent(key))
            {
                continue;
            }

            using var original = await storage.OpenReadAsync(key, cancellationToken);
            if (original is null)
            {
                continue;
            }

            using var buffer = new MemoryStream();
            await original.Content.CopyToAsync(buffer, cancellationToken);
            if (await Avatars.CreateAsync(processor, buffer.ToArray(), patience: null, cancellationToken) is not { } pictures)
            {
                // Not an image we can read: left as it is, and tried again on the next start.
                logger.LogWarning("Could not shrink the avatar of {Username}", user.Username);
                continue;
            }

            user.IconUrl = await Avatars.SaveAsync(storage, pictures, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await Avatars.DeleteAsync(storage, key, logger, cancellationToken);
            shrunk++;
        }

        return shrunk;
    }
}
