using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NetVips;

namespace Studiofed.Web.Tests;

public sealed class LargeImagesTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private readonly VipsImageProcessor _vips = new(NullLogger<VipsImageProcessor>.Instance);

    [Fact]
    public void WorkingBytes_CountsOnlyFormatsThatAreHeldWhole()
    {
        using var image = Image.Black(200, 100, bands: 3).Copy(interpretation: Enums.Interpretation.Srgb);

        // Streamed, whatever their size.
        Assert.Equal(0, Bytes(image.JpegsaveBuffer()));
        Assert.Equal(0, Bytes(image.PngsaveBuffer()));

        Assert.Equal(20_000 * 7, Bytes(image.JpegsaveBuffer(interlace: true)));
        Assert.Equal(20_000 * 4, Bytes(image.PngsaveBuffer(interlace: true)));
        Assert.Equal(20_000 * 5, Bytes(image.WebpsaveBuffer()));
        Assert.Equal(20_000 * 6, Bytes(VipsImageProcessorTests.AnimatedGif(200, 100, frames: 1)));
        Assert.Equal(64 * 48 * 5, Bytes(HeicSample.Bytes));
    }

    [Fact]
    public void WorkingBytes_SeesAProgressiveUltraHdrPhoto()
        // libvips' Ultra HDR loader, where it's built in, doesn't report that the picture is progressive.
        => Assert.Equal(64 * 48 * 7, Bytes(UltraHdrSample.Bytes));

    [Fact]
    public void WorkingBytes_CountsATiffAsHeldWhole_AtItsOwnDepth_WithItsTiles()
    {
        using var image = Image.Black(1000, 1000, bands: 3).Copy(interpretation: Enums.Interpretation.Srgb);
        using var deep = image.Cast(Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16);
        using var real = image.Cast(Enums.BandFormat.Float);
        using var low = image.Crop(0, 0, 1000, 16);

        Assert.Equal(1_000_000 * 5, Bytes(image.TiffsaveBuffer()));
        Assert.Equal(1_000_000 * 8, Bytes(deep.TiffsaveBuffer()));
        Assert.Equal(1_000_000 * 14, Bytes(real.TiffsaveBuffer()));
        Assert.Equal((1_000_000 * 5) + (4 * 128 * 128 * 3), Bytes(image.TiffsaveBuffer(tile: true, tileWidth: 128, tileHeight: 128)));
        // Tiles much taller than the picture are still decoded whole.
        Assert.Equal((16_000 * 5) + (2 * 512 * 512 * 3), Bytes(low.TiffsaveBuffer(tile: true, tileWidth: 512, tileHeight: 512)));
    }

    [Fact]
    public void WorkingBytes_AddsTheUncompressedPicture_ForAConversion()
    {
        using var image = Image.Black(200, 100, bands: 3).Copy(interpretation: Enums.Interpretation.Srgb);
        using var header = Image.NewFromBuffer(image.TiffsaveBuffer());

        Assert.Equal(20_000 * 5, LargeImages.WorkingBytes(header));
        Assert.Equal(20_000 * 8, LargeImages.WorkingBytes(header, fullSize: true));
    }

    [Fact]
    public async Task OnlyImagesThatNeedATurn_WaitForOne()
    {
        // 42 megapixels each: the progressive one is held whole to decode it, the other is streamed.
        byte[] progressive, ordinary, small;
        using (var image = Image.Black(7000, 6000, bands: 3).Copy(interpretation: Enums.Interpretation.Srgb))
        {
            progressive = image.JpegsaveBuffer(interlace: true);
            ordinary = image.JpegsaveBuffer();
        }

        using (var image = Image.Black(400, 300, bands: 3).Copy(interpretation: Enums.Interpretation.Srgb))
        {
            small = image.JpegsaveBuffer(interlace: true);
        }

        using var nothing = new CancellationTokenSource();
        Assert.Null(await LargeImages.EnterAsync(_vips, ordinary, null, nothing.Token));
        Assert.Null(await LargeImages.EnterAsync(_vips, small, null, nothing.Token));

        using (var turn = await EnterAsync(progressive))
        {
            Assert.NotNull(turn);

            // These go ahead while the turn is taken.
            Assert.Null(await EnterAsync(ordinary));
            Assert.Null(await EnterAsync(small));

            // Waiting holds no thread, and ends with the request or its patience.
            var waiting = LargeImages.EnterAsync(_vips, progressive, null, nothing.Token);
            await Assert.ThrowsAsync<ImagesBusyException>(() => LargeImages.EnterAsync(_vips, progressive, TimeSpan.FromMilliseconds(50), CancellationToken.None));
            Assert.False(waiting.IsCompleted);
            await nothing.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        // Neither of those kept a place.
        using var next = await EnterAsync(progressive);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task EachUpload_TakesOneTurn_AndGivesItBack()
    {
        // Needing a second turn while holding the first would never finish.
        var large = new FakeImageProcessor { Memory = LargeImages.TurnBytes, ConversionMemory = LargeImages.TurnBytes, ContentType = "image/heic", Animated = true };
        var file = new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "file", "photo.heic");
        using var db = TestInbox.NewDb();
        var uploads = new MediaUploads(db, new InMemoryMediaStorage(), Microsoft.Extensions.Options.Options.Create(new PostOptions { MaxDecodeBytes = long.MaxValue }), NullLogger<MediaUploads>.Instance, large);

        for (var i = 0; i < 2; i++)
        {
            Assert.NotNull(await Avatars.CreateAsync(large, [1], Patience, default).WaitAsync(Patience));
            Assert.NotNull(await ProfileHeaders.CreateAsync(large, [1], Patience, default).WaitAsync(Patience));
            // Converted, then given a blurhash.
            var (media, error) = await uploads.UploadAsync(Guid.NewGuid(), file, null).WaitAsync(Patience);
            Assert.Null(error);
            Assert.NotNull(media);
        }
    }

    [Fact]
    public async Task WaitingUploads_HoldNoThreads()
    {
        var large = new FakeImageProcessor { Memory = LargeImages.TurnBytes };
        using var turn = await LargeImages.EnterAsync(large, [1], Patience, default);
        using var gone = new CancellationTokenSource();

        // None of these would return if it blocked: they're all started from this one thread.
        var waiting = Enumerable.Range(0, 200).Select(_ => LargeImages.EnterAsync(large, [1], null, gone.Token)).ToList();

        Assert.All(waiting, x => Assert.False(x.IsCompleted));
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(waiting));
    }

    private Task<IDisposable?> EnterAsync(byte[] image) => LargeImages.EnterAsync(_vips, image, Patience, CancellationToken.None);

    private static long Bytes(byte[] image)
    {
        using var stream = new MemoryStream(image);
        return LargeImages.WorkingBytes(stream);
    }
}
