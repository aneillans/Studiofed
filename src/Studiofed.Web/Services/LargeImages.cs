using NetVips;

namespace Studiofed.Web.Services;

/// <summary>
/// Has the images that take a lot of memory to decode take turns, one at a time in this process. Most images never
/// wait: libvips streams an ordinary JPEG or PNG of any size, or shrinks it as it loads. It's formats that have
/// to be held whole (AVIF, HEIC, GIF, WebP, progressive JPEG, interlaced PNG) that add up when several are large.
/// </summary>
public static class LargeImages
{
    /// <summary>An image expected to need at least this much memory waits for its turn.</summary>
    public const long TurnBytes = 256_000_000;

    private static readonly SemaphoreSlim Turns = new(1);

    /// <summary>How long a request waits for a turn before it's refused, well within what a proxy waits for an answer.</summary>
    public static readonly TimeSpan RequestPatience = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Waits for a turn when the image needs one. Dispose what it returns once done; null when it didn't need one. Take
    /// it before any work that decodes an image (<see cref="IImageProcessor"/> doesn't), once for all the work on it: a
    /// second while holding the first would wait for ever. <paramref name="toJpeg"/> is for converting, which takes more.
    /// With <paramref name="patience"/>, an <see cref="ImagesBusyException"/> ends the wait after that long.
    /// </summary>
    public static Task<IDisposable?> EnterAsync(IImageProcessor processor, byte[] image, TimeSpan? patience, CancellationToken cancellationToken)
        => EnterAsync(processor, new MemoryStream(image, writable: false), patience, cancellationToken);

    /// <summary>As above, leaving the stream back at its start.</summary>
    public static async Task<IDisposable?> EnterAsync(IImageProcessor processor, Stream image, TimeSpan? patience, CancellationToken cancellationToken, bool toJpeg = false)
    {
        var bytes = processor.EstimateMemory(image, toJpeg);
        image.Position = 0;
        if (bytes < TurnBytes)
        {
            return null;
        }

        return await Turns.WaitAsync(patience ?? Timeout.InfiniteTimeSpan, cancellationToken) ? new Turn() : throw new ImagesBusyException();
    }

    /// <summary>As <see cref="WorkingBytes(Image, bool)"/>, reading the header from the image's own bytes.</summary>
    public static long WorkingBytes(Stream image, bool fullSize = false)
    {
        using var header = Image.NewFromStream(image, access: Enums.Access.Sequential);
        if (!Loader(header).StartsWith("uhdr", StringComparison.Ordinal))
        {
            return WorkingBytes(header, fullSize);
        }

        // uhdrload doesn't say whether the picture is progressive. It's an ordinary JPEG underneath, and jpegload does.
        image.Position = 0;
        using var jpeg = Image.JpegloadStream(image, access: Enums.Access.Sequential);
        return WorkingBytes(jpeg, fullSize);
    }

    /// <summary>
    /// Roughly the memory decoding takes, from the header: 0, or very little, for an image that's streamed. The bytes per pixel are
    /// rounded up from what libvips 8.19 was measured to use on 120 megapixel images.
    /// </summary>
    public static long WorkingBytes(Image header, bool fullSize = false)
    {
        var loader = Loader(header);
        var interlaced = header.Contains("interlaced") && header.Get("interlaced") is int and not 0;
        var deep = header.Format != Enums.BandFormat.Uchar;
        var perPixel = loader switch
        {
            // AVIF is HEIF with AV1 inside, and takes more than HEIC (HEVC) does.
            _ when loader.StartsWith("heif", StringComparison.Ordinal) => header.Contains("heif-compression")
                && string.Equals(header.Get("heif-compression") as string, "av1", StringComparison.OrdinalIgnoreCase) ? (deep ? 14 : 9) : (deep ? 9 : 5),
            _ when loader.StartsWith("jxl", StringComparison.Ordinal) => deep ? 14 : 7,
            _ when loader.StartsWith("gif", StringComparison.Ordinal) => 6,
            _ when loader.StartsWith("webp", StringComparison.Ordinal) => 5,
            _ when loader.StartsWith("jpeg", StringComparison.Ordinal) => interlaced ? 7 : 0,
            _ when loader.StartsWith("png", StringComparison.Ordinal) => interlaced ? (header.Bands * SampleBytes(header)) + 1 : 0,
            // Many TIFFs are streamed, but whether one can be depends on a layout the header doesn't fully give (strips,
            // tiles, separate colours), so all are counted as held whole.
            _ when loader.StartsWith("tiff", StringComparison.Ordinal) => (header.Bands * SampleBytes(header)) + 2,
            _ => 0
        };
        if (fullSize)
        {
            perPixel += header.Bands * SampleBytes(header);
        }

        return ((long)header.Width * header.Height * perPixel) + TileBytes(header);
    }

    // The TIFF tiles being decoded, several at a time. They're decoded whole, and can be far larger than the picture.
    private static long TileBytes(Image header)
    {
        if (!header.Contains("tile-width") || header.Get("tile-width") is not int width || width <= 0
            || !header.Contains("tile-height") || header.Get("tile-height") is not int height)
        {
            return 0;
        }

        var across = (header.Width + (long)width - 1) / width;
        return Math.Min(across, 4) * width * height * header.Bands * SampleBytes(header);
    }

    private static int SampleBytes(Image header) => header.Format switch
    {
        Enums.BandFormat.Uchar or Enums.BandFormat.Char => 1,
        Enums.BandFormat.Ushort or Enums.BandFormat.Short => 2,
        Enums.BandFormat.Uint or Enums.BandFormat.Int or Enums.BandFormat.Float => 4,
        Enums.BandFormat.Complex or Enums.BandFormat.Double => 8,
        _ => 16
    };

    private static string Loader(Image header) => header.Contains("vips-loader") ? header.Get("vips-loader") as string ?? "" : "";

    private sealed class Turn : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                Turns.Release();
            }
        }
    }
}

/// <summary>Too many large images are being worked on to take another now.</summary>
public sealed class ImagesBusyException() : Exception("Too many large images are waiting to be read.");
