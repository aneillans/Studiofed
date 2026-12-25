using Studiofed.Web.Models;
using NetVips;

namespace Studiofed.Web.Services;

public sealed class VipsImageProcessor : IImageProcessor
{
    // libvips' coordinate limit: passing it as the height bound lets the width alone set the scale.
    private const int Unbounded = 10_000_000;
    private const int WebpQuality = 82;
    // A converted upload becomes the stored original, so it stays close to the source.
    private const int JpegQuality = 90;

    private readonly ILogger<VipsImageProcessor> _logger;

    public VipsImageProcessor(ILogger<VipsImageProcessor> logger)
    {
        _logger = logger;
        // Every request works on a different image, so libvips' operation cache would only hold memory.
        Cache.Max = 0;
    }

    public (int Width, int Height)? ReadDimensions(Stream image)
    {
        try
        {
            using var header = Image.NewFromStream(image, access: Enums.Access.Sequential);
            var (width, height) = (header.Width, header.Height);
            // Orientations 5-8 are rotated a quarter turn, so the upright image swaps its axes.
            if (header.Contains("orientation") && header.Get("orientation") is int orientation && orientation >= 5)
            {
                (width, height) = (height, width);
            }

            return (width, height);
        }
        catch (Exception ex) when (ex is VipsException or TypeInitializationException or DllNotFoundException)
        {
            _logger.LogWarning(ex, "Could not read image dimensions");
            return null;
        }
    }

    public string? DetectContentType(Stream image)
    {
        try
        {
            using var header = Image.NewFromStream(image, access: Enums.Access.Sequential);
            var loader = header.Contains("vips-loader") ? header.Get("vips-loader") as string : null;
            return loader switch
            {
                null => null,
                _ when loader.StartsWith("jpeg", StringComparison.Ordinal) => "image/jpeg",
                // Ultra HDR (Pixel, recent Android) is a JPEG with a gain map; libvips 8.16+ opens it with uhdrload.
                _ when loader.StartsWith("uhdr", StringComparison.Ordinal) => "image/jpeg",
                _ when loader.StartsWith("png", StringComparison.Ordinal) => "image/png",
                _ when loader.StartsWith("gif", StringComparison.Ordinal) => "image/gif",
                _ when loader.StartsWith("webp", StringComparison.Ordinal) => "image/webp",
                // HEIF holds AVIF (AV1) and HEIC (HEVC); only AVIF shows in browsers.
                _ when loader.StartsWith("heif", StringComparison.Ordinal) => header.Contains("heif-compression")
                    && string.Equals(header.Get("heif-compression") as string, "av1", StringComparison.OrdinalIgnoreCase) ? "image/avif" : "image/heic",
                _ when loader.StartsWith("tiff", StringComparison.Ordinal) => "image/tiff",
                _ when loader.StartsWith("jxl", StringComparison.Ordinal) => "image/jxl",
                _ => "application/octet-stream"
            };
        }
        catch (Exception ex) when (ex is VipsException or TypeInitializationException or DllNotFoundException)
        {
            _logger.LogInformation(ex, "Upload isn't a decodable image");
            return null;
        }
    }

    public byte[]? ConvertToJpeg(byte[] image)
    {
        try
        {
            using var turn = LargeImages.Enter(image, fullSize: true);
            using var loaded = Image.NewFromBuffer(image);
            using var upright = loaded.Autorot();
            // CMYK goes through its own profile (or libvips' default) to sRGB, which replaces the profile. 16-bit and
            // float images drop to 8 bits in their own colour space, so an embedded profile (Display P3 …) still applies.
            using var colour = upright.Interpretation == Enums.Interpretation.Cmyk
                ? upright.IccTransform("srgb", embedded: true)
                : upright.Format == Enums.BandFormat.Uchar
                    ? upright.Copy()
                    : upright.Colourspace(upright.Interpretation is Enums.Interpretation.Grey16 or Enums.Interpretation.Bw ? Enums.Interpretation.Bw : Enums.Interpretation.Srgb);
            using var flat = colour.HasAlpha() ? colour.Flatten(background: [255, 255, 255]) : colour.Copy();
            return flat.JpegsaveBuffer(q: JpegQuality);
        }
        catch (Exception ex) when (ex is VipsException or TypeInitializationException or DllNotFoundException)
        {
            _logger.LogWarning(ex, "Could not convert an image to JPEG");
            return null;
        }
    }

    public string? ComputeBlurHash(Stream image)
    {
        try
        {
            using var turn = LargeImages.Enter(image);
            // A small upright copy is plenty: the hash only keeps 16 colour components.
            using var small = Image.ThumbnailStream(image, 64, height: 64, size: Enums.Size.Down);
            using var srgb = small.Interpretation == Enums.Interpretation.Srgb ? small.Copy() : small.Colourspace(Enums.Interpretation.Srgb);
            using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy();
            using var rgb = flat.Bands >= 3 ? flat.ExtractBand(0, n: 3) : flat.Bandjoin(flat, flat);
            using var bytes = rgb.Cast(Enums.BandFormat.Uchar);
            return BlurHash.Encode(bytes.WriteToMemory<byte>(), bytes.Width, bytes.Height);
        }
        catch (Exception ex) when (ex is VipsException or TypeInitializationException or DllNotFoundException)
        {
            _logger.LogWarning(ex, "Could not compute a blurhash");
            return null;
        }
    }

    public long EstimateMemory(Stream image, bool toJpeg = false)
    {
        try
        {
            return LargeImages.WorkingBytes(image, fullSize: toJpeg);
        }
        catch (Exception ex) when (ex is VipsException or TypeInitializationException or DllNotFoundException)
        {
            _logger.LogWarning(ex, "Could not estimate an image's memory");
            return 0;
        }
    }

    public bool IsAnimated(Stream image) => CountFrames(image) > 1;

    public int CountFrames(Stream image)
    {
        try
        {
            Span<byte> start = stackalloc byte[12];
            var read = image.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            if (!Animation.IsAnimatable(start[..read]))
            {
                return 1;
            }

            image.Position = 0;
            using var header = Image.NewFromStream(image, "[n=-1]", access: Enums.Access.Sequential);
            return header.Height / Math.Max(1, header.PageHeight);
        }
        catch (Exception ex) when (ex is VipsException or TypeInitializationException or DllNotFoundException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Could not count an image's frames");
            return 1;
        }
    }

    public byte[]? CreateAnimatedRendition(byte[] image, int width, Watermark? watermark = null)
    {
        var options = Animation.LoadOptions(image);
        if (options.Length == 0)
        {
            return null;
        }

        try
        {
            using var turn = LargeImages.Enter(image);
            using var scaled = Image.ThumbnailBuffer(image, width, optionString: options, height: Unbounded, size: Enums.Size.Down);
            var page = scaled.PageHeight;
            var frames = scaled.Height / Math.Max(1, page);
            if (frames <= 1 || frames > Animation.MaxFrames)
            {
                return null;
            }

            if (watermark is null || string.IsNullOrWhiteSpace(watermark.Text))
            {
                return scaled.WebpsaveBuffer(q: WebpQuality, keep: Enums.ForeignKeep.Icc);
            }

            // The watermark is drawn once on a clear layer the size of a frame, then laid over every frame.
            using var canvas = Image.Black(scaled.Width, page, bands: 4).Copy(interpretation: Enums.Interpretation.Srgb);
            using var overlay = Draw(canvas, watermark);
            var marked = Enumerable.Range(0, frames).Select(i =>
            {
                using var frame = scaled.Crop(0, i * page, scaled.Width, page);
                using var srgb = frame.Interpretation is Enums.Interpretation.Srgb or Enums.Interpretation.Rgb ? frame.Copy() : frame.Colourspace(Enums.Interpretation.Srgb);
                return srgb.Composite2(overlay, Enums.BlendMode.Over);
            }).ToArray();
            try
            {
                using var strip = Image.Arrayjoin(marked, across: 1);
                using var animated = strip.Mutate(m => m.Set(GValue.GIntType, "page-height", page));
                return animated.WebpsaveBuffer(q: WebpQuality, keep: Enums.ForeignKeep.Icc);
            }
            finally
            {
                foreach (var frame in marked)
                {
                    frame.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is VipsException or TypeInitializationException or DllNotFoundException)
        {
            _logger.LogWarning(ex, "Could not create a {Width}px animated rendition", width);
            return null;
        }
    }

    public byte[]? CreateSquare(byte[] image, int size)
    {
        try
        {
            using var turn = LargeImages.Enter(image);
            var options = Animation.LoadOptions(image);
            int width, frameHeight, frames;
            using (var header = Image.NewFromBuffer(image, options, access: Enums.Access.Sequential))
            {
                (width, frameHeight) = (header.Width, header.PageHeight);
                frames = header.Height / Math.Max(1, frameHeight);
            }

            // The shorter side, or the size asked for if that's smaller, so a small picture is cropped, not enlarged.
            size = Math.Min(size, Math.Min(width, frameHeight));
            if (frames <= 1 || frames > Animation.MaxFrames)
            {
                // A still image, or one with too many frames to hold safely, where the first frame stands in.
                using var still = Image.ThumbnailBuffer(image, size, height: size, crop: Enums.Interesting.Centre);
                return still.WebpsaveBuffer(q: WebpQuality, keep: Enums.ForeignKeep.Icc);
            }

            // libvips crops an animation as one tall strip, so each frame is scaled to cover the square and cropped on its own.
            var coverWidth = (int)Math.Ceiling(width * (double)size / Math.Min(width, frameHeight));
            using var scaled = Image.ThumbnailBuffer(image, coverWidth, optionString: options, height: Unbounded);
            var page = scaled.PageHeight;
            var side = Math.Min(size, Math.Min(scaled.Width, page));
            var (left, top) = ((scaled.Width - side) / 2, (page - side) / 2);
            var cropped = Enumerable.Range(0, scaled.Height / page).Select(i => scaled.Crop(left, i * page + top, side, side)).ToArray();
            try
            {
                using var strip = Image.Arrayjoin(cropped, across: 1);
                using var animated = strip.Mutate(m => m.Set(GValue.GIntType, "page-height", side));
                return animated.WebpsaveBuffer(q: WebpQuality, keep: Enums.ForeignKeep.Icc);
            }
            finally
            {
                foreach (var frame in cropped)
                {
                    frame.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is VipsException or TypeInitializationException or DllNotFoundException)
        {
            _logger.LogWarning(ex, "Could not create a {Size}px square", size);
            return null;
        }
    }

    public byte[]? CreateRendition(byte[] image, int width, Watermark? watermark = null)
    {
        try
        {
            using var turn = LargeImages.Enter(image);
            using var thumbnail = Image.ThumbnailBuffer(image, width, height: MediaRenditionService.MaxHeight, size: Enums.Size.Down);
            if (watermark is null || string.IsNullOrWhiteSpace(watermark.Text))
            {
                return thumbnail.WebpsaveBuffer(q: WebpQuality, keep: Enums.ForeignKeep.Icc);
            }

            using var marked = Draw(thumbnail, watermark);
            return marked.WebpsaveBuffer(q: WebpQuality, keep: Enums.ForeignKeep.Icc);
        }
        catch (Exception ex) when (ex is VipsException or TypeInitializationException or DllNotFoundException)
        {
            _logger.LogWarning(ex, "Could not create a {Width}px rendition", width);
            return null;
        }
    }

    // White text along the bottom, sized to the image width, drawn as the owner chose: on a translucent strip across
    // the bottom edge, on a translucent box behind the text only, or with a soft shadow and nothing behind it.
    private static Image Draw(Image image, Watermark watermark)
    {
        var rgb = image.Interpretation is Enums.Interpretation.Srgb or Enums.Interpretation.Rgb ? image.Copy() : image.Colourspace(Enums.Interpretation.Srgb);
        var hadAlpha = rgb.HasAlpha();
        var scale = watermark.Size switch { WatermarkSize.Small => 0.013, WatermarkSize.Large => 0.025, _ => 0.018 };
        var fontPx = Math.Max(10, (int)Math.Round(rgb.Width * scale));
        var pad = Math.Max(4, fontPx / 2);

        using var mask = Image.Text(System.Security.SecurityElement.Escape(watermark.Text), font: $"sans bold {fontPx}", dpi: 72, width: Math.Max(1, rgb.Width - (pad * 4)));
        using var white = mask.NewFromImage(255, 255, 255);
        using var textLayer = white.Bandjoin(mask).Copy(interpretation: Enums.Interpretation.Srgb);

        // Where the text's left edge goes, for a given margin from the side.
        int TextX(int margin) => watermark.Position switch
        {
            WatermarkPosition.BottomLeft => margin,
            WatermarkPosition.BottomCenter => Math.Max(0, (rgb.Width - mask.Width) / 2),
            _ => Math.Max(margin, rgb.Width - mask.Width - margin)
        };

        Image marked;
        switch (watermark.Style)
        {
            case WatermarkStyle.Box:
                {
                    var boxWidth = Math.Min(rgb.Width, mask.Width + (pad * 2));
                    var boxHeight = Math.Min(rgb.Height, mask.Height + pad);
                    var boxX = Math.Clamp(TextX(pad * 2) - pad, 0, rgb.Width - boxWidth);
                    var boxY = Math.Max(0, rgb.Height - boxHeight - pad);
                    using var box = Image.Black(boxWidth, boxHeight).NewFromImage(0, 0, 0, 130).Copy(interpretation: Enums.Interpretation.Srgb);
                    using var boxed = rgb.Composite2(box, Enums.BlendMode.Over, x: boxX, y: boxY);
                    marked = boxed.Composite2(textLayer, Enums.BlendMode.Over, x: boxX + pad, y: boxY + (pad / 2));
                    break;
                }

            case WatermarkStyle.Shadow:
                {
                    var sigma = Math.Max(1.0, fontPx / 6.0);
                    var border = (int)Math.Ceiling(sigma * 3);
                    using var padded = mask.Embed(border, border, mask.Width + (border * 2), mask.Height + (border * 2));
                    using var blurred = padded.Gaussblur(sigma);
                    using var shadowAlpha = (blurred * 0.9).Cast(Enums.BandFormat.Uchar);
                    using var black = shadowAlpha.NewFromImage(0, 0, 0);
                    using var shadow = black.Bandjoin(shadowAlpha).Copy(interpretation: Enums.Interpretation.Srgb);
                    var x = TextX(pad);
                    var y = Math.Max(0, rgb.Height - mask.Height - pad);
                    var offset = Math.Max(1, fontPx / 12);
                    using var shaded = rgb.Composite2(shadow, Enums.BlendMode.Over, x: x - border + offset, y: y - border + offset);
                    marked = shaded.Composite2(textLayer, Enums.BlendMode.Over, x: x, y: y);
                    break;
                }

            default:
                {
                    var bandHeight = Math.Min(rgb.Height, mask.Height + (pad * 2));
                    using var band = Image.Black(rgb.Width, bandHeight).NewFromImage(0, 0, 0, 120).Copy(interpretation: Enums.Interpretation.Srgb);
                    using var banded = rgb.Composite2(band, Enums.BlendMode.Over, x: 0, y: rgb.Height - bandHeight);
                    marked = banded.Composite2(textLayer, Enums.BlendMode.Over, x: TextX(pad), y: rgb.Height - bandHeight + pad);
                    break;
                }
        }

        rgb.Dispose();
        if (hadAlpha)
        {
            return marked;
        }

        using (marked)
        {
            return marked.Flatten();
        }
    }
}
