using Studiofed.Web.Services;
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

        Assert.Null(LargeImages.Enter(ordinary));
        Assert.Null(LargeImages.Enter(small));

        Task<byte[]?> rendition;
        Task<string?> hash;
        using (var turn = await Task.Run(() => LargeImages.Enter(progressive)).WaitAsync(Patience))
        {
            Assert.NotNull(turn);
            rendition = Task.Run(() => _vips.CreateRendition(progressive, 480));
            hash = Task.Run(() => _vips.ComputeBlurHash(new MemoryStream(progressive)));

            // These go ahead while the turn is taken.
            Assert.NotNull(await Task.Run(() => _vips.CreateRendition(ordinary, 480)).WaitAsync(Patience));
            Assert.NotNull(await Task.Run(() => _vips.CreateSquare(small, 100)).WaitAsync(Patience));
            await Task.Delay(300);
            Assert.False(rendition.IsCompleted);
            Assert.False(hash.IsCompleted);
        }

        Assert.NotNull(await rendition.WaitAsync(Patience));
        Assert.NotNull(await hash.WaitAsync(Patience));
    }

    [Fact]
    public async Task ATurn_IsGivenBack_WhenAnImageCantBeDecoded()
    {
        // The header reads as a large progressive JPEG; nothing after it does.
        byte[] cut;
        using (var image = Image.Black(7000, 6000, bands: 3).Copy(interpretation: Enums.Interpretation.Srgb))
        {
            cut = image.JpegsaveBuffer(interlace: true)[..2000];
        }

        for (var i = 0; i < 3; i++)
        {
            await Task.Run(() => _vips.CreateRendition(cut, 480)).WaitAsync(Patience);
            await Task.Run(() => _vips.ConvertToJpeg("not an image"u8.ToArray())).WaitAsync(Patience);
        }
    }

    private static long Bytes(byte[] image)
    {
        using var stream = new MemoryStream(image);
        return LargeImages.WorkingBytes(stream);
    }
}
