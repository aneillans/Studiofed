using Microsoft.Extensions.Logging.Abstractions;
using NetVips;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

/// <summary>Animated GIF and WebP handling, with the real libvips processor.</summary>
public sealed class AnimatedMediaTests
{
    private readonly VipsImageProcessor _processor = new(NullLogger<VipsImageProcessor>.Instance);

    [Fact]
    public void IsAnimated_OnlyForImagesWithSeveralFrames()
    {
        Assert.True(_processor.IsAnimated(new MemoryStream(VipsImageProcessorTests.AnimatedGif(120, 80, frames: 3))));
        Assert.False(_processor.IsAnimated(new MemoryStream(VipsImageProcessorTests.AnimatedGif(120, 80, frames: 1))));
        Assert.False(_processor.IsAnimated(new MemoryStream(Jpeg(120, 80))));
        Assert.False(_processor.IsAnimated(new MemoryStream("GIF89a not really"u8.ToArray())));
    }

    [Fact]
    public void AnimatedRendition_KeepsEveryFrame_AndNeverEnlarges()
    {
        var gif = VipsImageProcessorTests.AnimatedGif(1200, 600, frames: 4);

        using var small = Image.NewFromBuffer(_processor.CreateAnimatedRendition(gif, 480)!, "[n=-1]");
        using var big = Image.NewFromBuffer(_processor.CreateAnimatedRendition(VipsImageProcessorTests.AnimatedGif(300, 200, frames: 2), 960)!, "[n=-1]");

        Assert.Equal((480, 240, 4), (small.Width, small.PageHeight, small.Height / small.PageHeight));
        Assert.Equal("webpload_buffer", small.Get("vips-loader"));
        Assert.Equal((300, 200, 2), (big.Width, big.PageHeight, big.Height / big.PageHeight));
    }

    [Fact]
    public void AnimatedRendition_WatermarksEveryFrame()
    {
        var gif = VipsImageProcessorTests.AnimatedGif(480, 240, frames: 3);

        using var marked = Image.NewFromBuffer(_processor.CreateAnimatedRendition(gif, 480, new Watermark("CC BY 4.0"))!, "[n=-1]");

        Assert.Equal(3, marked.Height / marked.PageHeight);
        // The frames are flat greys of at most 120, so white text in the bottom of each one is the watermark.
        var page = marked.PageHeight;
        for (var frame = 0; frame < 3; frame++)
        {
            using var bottom = marked.Crop(0, (frame * page) + (page * 3 / 4), marked.Width, page / 4).ExtractBand(0);
            using var top = marked.Crop(0, frame * page, marked.Width, page / 4).ExtractBand(0);
            Assert.True(bottom.Max() > 200, $"frame {frame} has no watermark");
            Assert.True(top.Max() <= 125, $"frame {frame} is marked at the top");
        }
    }

    [Fact]
    public void AnimatedRendition_IsNullForStillImages()
    {
        Assert.Null(_processor.CreateAnimatedRendition(Jpeg(200, 100), 480));
        Assert.Null(_processor.CreateAnimatedRendition(VipsImageProcessorTests.AnimatedGif(200, 100, frames: 1), 480));
    }

    [Fact]
    public async Task CreateAll_MakesMovingCopiesOnlyForAnimations()
    {
        var storage = new InMemoryMediaStorage();
        storage.Objects["a.gif"] = ([1], "image/gif");
        storage.Objects["b.jpg"] = ([1], "image/jpeg");
        var processor = new FakeImageProcessor { Animated = true };
        var renditions = new MediaRenditionService(storage, processor, NullLogger<MediaRenditionService>.Instance);

        await renditions.CreateAllAsync("a.gif", animated: true);
        await renditions.CreateAllAsync("b.jpg");

        Assert.Equal(MediaRenditionService.KeysFor("a.gif", animated: true).Order(), storage.Objects.Keys.Where(x => x.StartsWith("a.gif.", StringComparison.Ordinal)).Order());
        Assert.Equal(MediaRenditionService.KeysFor("b.jpg").Order(), storage.Objects.Keys.Where(x => x.StartsWith("b.jpg.", StringComparison.Ordinal)).Order());
        Assert.Equal([480, 960], processor.AnimatedWidths);
    }

    [Theory]
    [InlineData(100, 480)]
    [InlineData(600, 960)]
    [InlineData(2400, 960)]
    public void MovingCopies_SnapToTheirOwnWidths(int requested, int expected)
        => Assert.Equal(expected, MediaRenditionService.SnapWidth(requested, animated: true));

    private static byte[] Jpeg(int width, int height)
    {
        using var black = Image.Black(width, height, bands: 3);
        return black.JpegsaveBuffer();
    }
}
