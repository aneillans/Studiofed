using NetVips;
using Studiofed.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Studiofed.Web.Tests;

// Runs real libvips (the linux-x64 native package) against images generated in memory.
public sealed class VipsImageProcessorTests
{
    private readonly VipsImageProcessor _processor = new(NullLogger<VipsImageProcessor>.Instance);

    [Fact]
    public void ReadDimensions_ReturnsWidthAndHeight()
    {
        using var stream = new MemoryStream(Jpeg(600, 400));

        Assert.Equal((600, 400), _processor.ReadDimensions(stream));
    }

    [Fact]
    public void ReadDimensions_SwapsAxes_ForQuarterTurnOrientation()
    {
        using var stream = new MemoryStream(Jpeg(600, 400, orientation: 6));

        Assert.Equal((400, 600), _processor.ReadDimensions(stream));
    }

    [Fact]
    public void ReadDimensions_ReturnsNull_ForNonImage()
    {
        using var stream = new MemoryStream("<svg onload=alert(1)>"u8.ToArray());

        Assert.Null(_processor.ReadDimensions(stream));
    }

    [Fact]
    public void CreateRendition_ScalesToWidth_AsWebp()
    {
        var rendition = _processor.CreateRendition(Jpeg(600, 400), 480);

        using var image = Image.NewFromBuffer(rendition!);
        Assert.Equal((480, 320), (image.Width, image.Height));
        Assert.Equal("webpload_buffer", image.Get("vips-loader"));
    }

    [Fact]
    public void CreateRendition_ScalesPortraitByWidth_NotByLongestSide()
    {
        var rendition = _processor.CreateRendition(Jpeg(400, 600), 200);

        using var image = Image.NewFromBuffer(rendition!);
        Assert.Equal((200, 300), (image.Width, image.Height));
    }

    [Fact]
    public void CreateRendition_NeverUpscales()
    {
        var rendition = _processor.CreateRendition(Jpeg(600, 400), 2400);

        using var image = Image.NewFromBuffer(rendition!);
        Assert.Equal((600, 400), (image.Width, image.Height));
    }

    [Fact]
    public void CreateRendition_RotatesUpright_AndDropsExif()
    {
        var source = Jpeg(600, 400, orientation: 6);
        using (var original = Image.NewFromBuffer(source))
        {
            Assert.True(original.Contains("exif-data"));
        }

        var rendition = _processor.CreateRendition(source, 2400);

        using var image = Image.NewFromBuffer(rendition!);
        Assert.Equal((400, 600), (image.Width, image.Height));
        Assert.False(image.Contains("exif-data"));
    }

    [Theory]
    [InlineData(1200, 800, 400, 400)]
    [InlineData(800, 1600, 200, 200)]
    [InlineData(150, 90, 400, 90)]
    public void CreateSquare_CropsToASquare_WithoutEnlarging(int width, int height, int size, int expected)
    {
        using var square = Image.NewFromBuffer(_processor.CreateSquare(Jpeg(width, height), size)!);

        Assert.Equal((expected, expected), (square.Width, square.Height));
        Assert.Equal("webpload_buffer", square.Get("vips-loader"));
    }

    [Fact]
    public void CreateSquare_KeepsAnAnimatedGifMoving()
    {
        using var square = Image.NewFromBuffer(_processor.CreateSquare(AnimatedGif(600, 300, frames: 3), 200)!, "[n=-1]");

        Assert.Equal(200, square.Width);
        Assert.Equal(200, square.PageHeight);
        Assert.Equal(3, square.Height / square.PageHeight);
        Assert.Equal([100, 100, 100], (int[])square.Get("delay"));
        // Each frame keeps its own grey: the middle of the second is lighter than the middle of the first.
        Assert.True(square.Getpoint(100, 300)[0] > square.Getpoint(100, 100)[0]);
    }

    [Fact]
    public void CreateSquare_ReturnsNull_ForNonImage()
    {
        Assert.Null(_processor.CreateSquare("not an image"u8.ToArray(), 400));
    }

    [Fact]
    public void CreateRendition_ReturnsNull_ForNonImage()
    {
        Assert.Null(_processor.CreateRendition("not an image"u8.ToArray(), 480));
    }

    // A GIF of solid frames, each a different grey, stacked as libvips holds an animation.
    internal static byte[] AnimatedGif(int width, int height, int frames)
    {
        var pages = Enumerable.Range(0, frames).Select(i => Image.Black(width, height, bands: 3) + (i * 60)).ToArray();
        using var strip = Image.Arrayjoin(pages, across: 1);
        using var animated = strip.Mutate(m =>
        {
            m.Set(GValue.GIntType, "page-height", height);
            m.Set(GValue.ArrayIntType, "delay", Enumerable.Repeat(100, frames).ToArray());
        });
        foreach (var page in pages)
        {
            page.Dispose();
        }

        return animated.GifsaveBuffer();
    }

    [Fact]
    public void DetectContentType_ReturnsJpeg_ForUltraHdr()
    {
        // Pixel and recent Android cameras write Ultra HDR: a JPEG with a gain map, which libvips opens with uhdrload.
        var ultraHdr = UltraHdrJpeg(64, 48);
        using (var check = Image.NewFromBuffer(ultraHdr))
        {
            Assert.StartsWith("uhdrload", (string)check.Get("vips-loader"));
        }

        using var stream = new MemoryStream(ultraHdr);

        Assert.Equal("image/jpeg", _processor.DetectContentType(stream));
    }

    [Fact]
    public void CreateRendition_HandlesUltraHdr()
    {
        var rendition = _processor.CreateRendition(UltraHdrJpeg(64, 48), 32);

        using var image = Image.NewFromBuffer(rendition!);
        Assert.Equal((32, 24), (image.Width, image.Height));
    }

    private static byte[] Jpeg(int width, int height, int? orientation = null)
    {
        using var black = Image.Black(width, height, bands: 3);
        using var image = orientation is { } value ? black.Mutate(m => m.Set(GValue.GIntType, "orientation", value)) : black.Copy();
        return image.JpegsaveBuffer();
    }

    private static byte[] UltraHdrJpeg(int width, int height)
    {
        using var gainmap = Image.Black(width / 4, height / 4) + 128;
        var gainmapJpeg = gainmap.Cast(Enums.BandFormat.Uchar).JpegsaveBuffer();
        using var basis = (Image.Black(width, height, bands: 3) + new double[] { 120, 80, 40 }).Cast(Enums.BandFormat.Uchar);
        using var tagged = basis.Copy(interpretation: Enums.Interpretation.Srgb).Mutate(m =>
        {
            m.Set(GValue.BlobType, "gainmap-data", gainmapJpeg);
            foreach (var (name, value) in new[] { ("gainmap-max-content-boost", 2.0), ("gainmap-min-content-boost", 1.0), ("gainmap-gamma", 1.0), ("gainmap-offset-sdr", 0.0), ("gainmap-offset-hdr", 0.0) })
            {
                m.Set(GValue.ArrayDoubleType, name, new[] { value, value, value });
            }

            m.Set(GValue.GDoubleType, "gainmap-hdr-capacity-min", 1.0);
            m.Set(GValue.GDoubleType, "gainmap-hdr-capacity-max", 2.0);
            m.Set(GValue.GIntType, "gainmap-use-base-cg", 1);
            m.Set(GValue.GIntType, "gainmap-scale-factor", 4);
        });
        return tagged.UhdrsaveBuffer();
    }
}
