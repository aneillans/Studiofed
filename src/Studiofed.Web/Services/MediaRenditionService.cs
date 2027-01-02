using Studiofed.Web.Models;
using System.Security.Cryptography;

namespace Studiofed.Web.Services;

/// <summary>
/// Smaller WebP copies of uploaded images, stored next to the original as <c>{key}.w{width}.webp</c>, and for an
/// animated GIF or WebP also as moving copies, <c>{key}.w{width}.anim.webp</c>. They are created in the background
/// after upload, and on first request for anything that has none yet.
/// </summary>
public sealed class MediaRenditionService(IMediaStorage storage, IImageProcessor processor, ILogger<MediaRenditionService> logger)
{
    private static readonly System.Buffers.SearchValues<char> LowerHex = System.Buffers.SearchValues.Create("0123456789abcdef");

    /// <summary>The widths served. Requests snap up to one of these so clients can't make the server render arbitrary sizes.</summary>
    public static readonly IReadOnlyList<int> Widths = [480, 960, 1600, 2400];

    /// <summary>
    /// The widths an animation is served at. Every frame is stored, so only the two sizes grids and the photo page
    /// need are made; animated GIFs are rarely larger anyway.
    /// </summary>
    public static readonly IReadOnlyList<int> AnimatedWidths = [480, 960];

    /// <summary>The tallest a WebP can be. A rendition that would be taller is made narrower than its width instead.</summary>
    public const int MaxHeight = 16383;

    // Decoding large originals is CPU and memory heavy; cap how many run at once across all requests.
    private static readonly SemaphoreSlim Gate = new(Math.Max(2, Environment.ProcessorCount / 2));

    // Images that take turns to decode (see LargeImages) queue here, so they don't hold up the rest while they wait.
    private static readonly SemaphoreSlim LargeGate = new(1);

    public static int SnapWidth(int requested, bool animated = false)
    {
        var widths = animated ? AnimatedWidths : Widths;
        foreach (var width in widths)
        {
            if (width >= requested)
            {
                return width;
            }
        }

        return widths[^1];
    }

    /// <summary>
    /// Where a rendition is stored. A watermarked one carries its watermark's tag, so renditions made for an older
    /// licence or setting are never served for the current one.
    /// </summary>
    public static string KeyFor(string originalKey, int width, Watermark? watermark = null, bool animated = false)
        => $"{originalKey}.w{width}{(watermark?.Tag is { } tag ? $".{tag}" : "")}{(animated ? AnimatedSuffix : "")}.webp";

    private const string AnimatedSuffix = ".anim";

    /// <summary>
    /// Every rendition key an original can have, whether or not each has been created yet; with
    /// <paramref name="animated"/>, the moving ones too.
    /// </summary>
    public static IEnumerable<string> KeysFor(string originalKey, Watermark? watermark = null, bool animated = false)
        => Widths.Select(width => KeyFor(originalKey, width, watermark))
            .Concat((animated ? AnimatedWidths : []).Select(width => KeyFor(originalKey, width, watermark, animated: true)));

    /// <summary>
    /// Deletes every stored rendition of <paramref name="originalKey"/> except those <paramref name="current"/> uses
    /// (with <paramref name="keepCurrent"/> false, all of them), whatever watermark they were made for: renditions of
    /// an older licence or watermark setting, or unmarked ones made before the owner turned watermarks on. Lists the
    /// storage rather than guessing keys, so nothing is left behind. Returns how many it deleted.
    /// </summary>
    public static async Task<int> RemoveStaleAsync(IMediaStorage storage, string originalKey, Watermark? current, bool keepCurrent = true, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(originalKey))
        {
            return 0;
        }

        // Moving copies of the current watermark are kept too; a still image simply has none.
        var keep = keepCurrent ? KeysFor(originalKey, current, animated: true).ToHashSet(StringComparer.Ordinal) : [];
        var deleted = 0;
        foreach (var key in await storage.ListAsync($"{originalKey}.w", cancellationToken))
        {
            if (!keep.Contains(key) && IsRenditionOf(originalKey, key))
            {
                await storage.DeleteAsync(key, cancellationToken);
                deleted++;
            }
        }

        return deleted;
    }

    // {original}.w{width}.webp or {original}.w{width}.{tag}.webp, either with .anim before .webp, and nothing else
    // that shares the prefix.
    private static bool IsRenditionOf(string originalKey, string key)
    {
        var rest = key.AsSpan(originalKey.Length);
        if (!rest.StartsWith(".w") || !rest.EndsWith(".webp"))
        {
            return false;
        }

        var middle = rest[2..^5];
        if (middle.EndsWith(AnimatedSuffix))
        {
            middle = middle[..^AnimatedSuffix.Length];
        }

        var dot = middle.IndexOf('.');
        var width = dot < 0 ? middle : middle[..dot];
        var tag = dot < 0 ? [] : middle[(dot + 1)..];
        return width.Length > 0 && int.TryParse(width, out _)
            && (dot < 0 || (tag.Length == 10 && !tag.ContainsAnyExcept(LowerHex)));
    }

    /// <summary>
    /// Opens the rendition, creating and storing it first if it doesn't exist. Null when the original is missing
    /// or isn't a decodable image, in which case the caller serves the original.
    /// </summary>
    public async Task<MediaObject?> OpenAsync(string originalKey, int width, Watermark? watermark = null, bool animated = false, CancellationToken cancellationToken = default)
    {
        var key = KeyFor(originalKey, width, watermark, animated);
        var stored = await storage.OpenReadAsync(key, cancellationToken);
        if (stored is not null)
        {
            return stored;
        }

        var created = await CreateMissingAsync(originalKey, [(width, animated)], watermark, cancellationToken);
        if (created.TryGetValue((width, animated), out var bytes))
        {
            return new MediaObject(new MemoryStream(bytes, writable: false), "image/webp", bytes.Length, ETagFor(bytes), DateTimeOffset.UtcNow);
        }

        // Either another request stored it while this one waited, or the original isn't an image (null).
        return await storage.OpenReadAsync(key, cancellationToken);
    }

    /// <summary>
    /// Creates and stores every rendition the original doesn't have yet, reading the original once; with
    /// <paramref name="animated"/>, the moving ones too.
    /// </summary>
    public Task CreateAllAsync(string originalKey, Watermark? watermark = null, bool animated = false, CancellationToken cancellationToken = default)
        => CreateMissingAsync(
            originalKey,
            [.. Widths.Select(width => (width, false)), .. (animated ? AnimatedWidths : []).Select(width => (width, true))],
            watermark,
            cancellationToken);

    /// <summary>Renders and stores the renditions that don't exist yet, returning only those it rendered.</summary>
    private async Task<Dictionary<(int Width, bool Animated), byte[]>> CreateMissingAsync(string originalKey, IReadOnlyList<(int Width, bool Animated)> renditions, Watermark? watermark, CancellationToken cancellationToken)
        => await CreateMissingAsync(originalKey, renditions, watermark, large: false, cancellationToken)
            ?? await CreateMissingAsync(originalKey, renditions, watermark, large: true, cancellationToken)
            ?? [];

    // Null when the original turns out to be large and this isn't the large images' queue. It's read again there, so
    // that nothing is held while it waits.
    private async Task<Dictionary<(int Width, bool Animated), byte[]>?> CreateMissingAsync(string originalKey, IReadOnlyList<(int Width, bool Animated)> renditions, Watermark? watermark, bool large, CancellationToken cancellationToken)
    {
        var created = new Dictionary<(int Width, bool Animated), byte[]>();
        var gate = large ? LargeGate : Gate;
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Another request may have stored some of these while this one waited.
            var missing = new List<(int Width, bool Animated)>();
            foreach (var rendition in renditions)
            {
                using var existing = await storage.OpenReadAsync(KeyFor(originalKey, rendition.Width, watermark, rendition.Animated), cancellationToken);
                if (existing is null)
                {
                    missing.Add(rendition);
                }
            }

            if (missing.Count == 0)
            {
                return created;
            }

            byte[] source;
            using (var original = await storage.OpenReadAsync(originalKey, cancellationToken))
            {
                if (original is null)
                {
                    return created;
                }

                source = await ReadAllAsync(original.Content, cancellationToken);
            }

            if (!large && processor.EstimateMemory(new MemoryStream(source, writable: false)) >= LargeImages.TurnBytes)
            {
                return null;
            }

            foreach (var (width, animated) in missing)
            {
                byte[]? rendition;
                // A turn for each, so uploads get theirs in between.
                using (await LargeImages.EnterAsync(processor, source, patience: null, cancellationToken))
                {
                    rendition = animated
                        ? processor.CreateAnimatedRendition(source, width, watermark)
                        : processor.CreateRendition(source, width, watermark);
                }

                if (rendition is null)
                {
                    // A still that fails means the original isn't a decodable image, so no width will work. A moving
                    // one that fails (too many frames, say) leaves the caller to serve a still instead.
                    if (animated)
                    {
                        continue;
                    }

                    break;
                }

                created[(width, animated)] = rendition;
                try
                {
                    await storage.SaveObjectAsync(KeyFor(originalKey, width, watermark, animated), rendition, "image/webp", cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Still serve what was rendered; the next request tries storing it again.
                    logger.LogWarning(ex, "Could not store the {Width}px rendition of {Key}", width, originalKey);
                }
            }

            return created;
        }
        finally
        {
            gate.Release();
        }
    }

    // S3 reports an object's ETag as the MD5 of its bytes, so a freshly rendered response matches later stored ones.
#pragma warning disable CA5351 // Names the content for caches; nothing relies on it for security.
    private static string ETagFor(byte[] bytes) => $"\"{Convert.ToHexStringLower(MD5.HashData(bytes))}\"";
#pragma warning restore CA5351

    private static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }
}
