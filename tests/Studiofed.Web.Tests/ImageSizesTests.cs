using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetVips;

namespace Studiofed.Web.Tests;

public sealed class ImageSizesTests
{
    private readonly VipsImageProcessor _vips = new(NullLogger<VipsImageProcessor>.Instance);

    [Theory]
    [InlineData(12_000, 10_000, false)]
    [InlineData(12_001, 10_000, true)]
    [InlineData(65_535, 65_535, true)]
    public void AStill_IsHeldToThePixelLimit(int width, int height, bool refused)
        => Assert.Equal(refused, ImageSizes.Problem(new FakeImageProcessor { Dimensions = (width, height) }, Any(), new PostOptions()) is not null);

    [Theory]
    // An ordinary large GIF passes, though its frames together are over the limit for a still.
    [InlineData(800, 600, 300, false)]
    [InlineData(1000, 1000, 500, false)]
    [InlineData(4000, 3000, 100, true)]
    // Only the first of this many frames is ever decoded.
    [InlineData(4000, 3000, 501, false)]
    public void AnAnimation_IsHeldToATotalAcrossItsFrames(int width, int height, int frames, bool refused)
        => Assert.Equal(refused, ImageSizes.Problem(new FakeImageProcessor { Dimensions = (width, height), Animated = true, Frames = frames }, Any(), new PostOptions()) is not null);

    [Fact]
    public void CountFrames_ReadsRealImages()
    {
        Assert.Equal(3, _vips.CountFrames(new MemoryStream(VipsImageProcessorTests.AnimatedGif(120, 80, frames: 3))));
        Assert.Equal(1, _vips.CountFrames(new MemoryStream(VipsImageProcessorTests.AnimatedGif(120, 80, frames: 1))));
        Assert.Equal(1, _vips.CountFrames(new MemoryStream(Png(120, 80))));
        Assert.Equal(1, _vips.CountFrames(new MemoryStream("GIF89a not really"u8.ToArray())));
    }

    [Fact]
    public async Task ASmallFile_WithTooManyPixels_IsRefused()
    {
        var bytes = Png(12_100, 10_000);
        Assert.True(bytes.Length < 1_000_000);

        Assert.Equal("flat.png has more than 120 megapixels.", await UploadAsync(_vips, bytes, "flat.png"));
    }

    [Fact]
    public async Task ARealAnimation_IsMeasuredByItsFrame()
    {
        var gif = VipsImageProcessorTests.AnimatedGif(1100, 1000, frames: 3);

        Assert.Equal("a.gif has more than 1 megapixels.", await UploadAsync(_vips, gif, "a.gif", maxPixels: 1_000_000));
        Assert.Null(await UploadAsync(_vips, gif, "a.gif", maxPixels: 1_100_000));
    }

    [Theory]
    [InlineData("image/heic")]
    [InlineData("image/tiff")]
    public async Task AnUpload_IsRefused_BeforeItsConverted(string contentType)
    {
        var processor = new FakeImageProcessor { ContentType = contentType, Dimensions = (20_000, 20_000) };

        Assert.Equal("scan has more than 120 megapixels.", await UploadAsync(processor, [1], "scan"));
        Assert.Equal(0, processor.Conversions);
    }

    [Fact]
    public async Task AnUpload_IsHeldToTheMemorySetting()
    {
        var processor = new FakeImageProcessor { ContentType = "image/avif", Dimensions = (9000, 8000), Memory = 1_000_000_001 };

        Assert.Equal("p.avif takes too much memory to open; try a smaller copy, or an ordinary JPEG.", await UploadAsync(processor, [1], "p.avif"));
        Assert.Null(await UploadAsync(processor, [1], "p.avif", maxMemory: 1_000_000_001));
    }

    [Fact]
    public async Task AnUploadThatsConverted_IsHeldToWhatConvertingTakes()
    {
        var processor = new FakeImageProcessor { ContentType = "image/heic", Dimensions = (9000, 8000), Memory = 1, ConversionMemory = 1_000_000_001 };

        Assert.Contains("too much memory", await UploadAsync(processor, [1], "p.heic"));
        Assert.Equal(0, processor.Conversions);
        // One kept as it is only has to be resized.
        Assert.Null(await UploadAsync(new FakeImageProcessor { ContentType = "image/avif", Dimensions = (9000, 8000), Memory = 1, ConversionMemory = 1_000_000_001 }, [1], "p.avif"));
    }

    [Fact]
    public async Task ARealImage_IsHeldToTheMemorySetting()
    {
        // 64 x 48, at 5 bytes a pixel to decode and 3 more to convert.
        Assert.Contains("too much memory", await UploadAsync(_vips, HeicSample.Bytes, "p.heic", maxMemory: (64 * 48 * 8) - 1));
        Assert.Null(await UploadAsync(_vips, HeicSample.Bytes, "p.heic", maxMemory: 64 * 48 * 8));
    }

    // Posts from the website and from Mastodon apps are checked by the same code; this is the apps' way in.
    // Answers why the upload was refused, having checked that a refused one leaves nothing behind.
    private static async Task<string?> UploadAsync(IImageProcessor processor, byte[] bytes, string name, long maxPixels = 120_000_000, long maxMemory = 1_000_000_000)
    {
        await using var db = NewDb();
        var storage = new InMemoryMediaStorage();
        var uploads = new MediaUploads(db, storage, Microsoft.Extensions.Options.Options.Create(new PostOptions { MaxPixels = maxPixels, MaxDecodeBytes = maxMemory }), NullLogger<MediaUploads>.Instance, processor);

        var (media, error) = await uploads.UploadAsync(Guid.NewGuid(), FormFile(bytes, name), null);

        Assert.Equal(error is null, media is not null);
        Assert.Equal(error is null ? 1 : 0, storage.Objects.Count);
        return error;
    }

    [Fact]
    public async Task TheLogo_IsHeldToTheSameLimit()
    {
        await using var db = NewDb();
        var processor = new FakeImageProcessor { Dimensions = (20_000, 20_000) };
        var storage = new InMemoryMediaStorage();
        var controller = new OpsBrandingController(new AlwaysOps(), new Branding(db), storage, NullLogger<OpsBrandingController>.Instance, processor)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var refused = Assert.IsType<BadRequestObjectResult>(await controller.UploadLogo(FormFile([1], "logo.png"), default));

        Assert.Contains("120 megapixels", System.Text.Json.JsonSerializer.Serialize(refused.Value));
        Assert.Empty(processor.RenderedWidths);
        Assert.Empty(storage.Objects);
    }

    private static MemoryStream Any() => new([1]);

    private static byte[] Png(int width, int height)
    {
        using var image = Image.Black(width, height, bands: 3).Copy(interpretation: Enums.Interpretation.Srgb);
        return image.PngsaveBuffer();
    }

    private static FormFile FormFile(byte[] bytes, string name)
        => new(new MemoryStream(bytes), 0, bytes.Length, "file", name) { Headers = new HeaderDictionary(), ContentType = "image/png" };

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class AlwaysOps : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
