using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;

namespace Studiofed.Web.Tests;

/// <summary>An object store keyed like S3, recording every read and write.</summary>
internal sealed class InMemoryMediaStorage : IMediaStorage
{
    public Dictionary<string, (byte[] Content, string ContentType)> Objects { get; } = [];

    public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([.. Objects.Keys.Where(x => x.StartsWith(prefix, StringComparison.Ordinal))]);
    public List<string> Reads { get; } = [];
    public List<string> Writes { get; } = [];

    public Task<string> SaveAsync(IFormFile file, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task SaveObjectAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken = default)
    {
        Writes.Add(objectKey);
        Objects[objectKey] = (content, contentType);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        Objects.Remove(objectKey);
        return Task.CompletedTask;
    }

    public Task<MediaObject?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        Reads.Add(objectKey);
        return Task.FromResult(Objects.TryGetValue(objectKey, out var stored)
            ? new MediaObject(new MemoryStream(stored.Content), stored.ContentType, stored.Content.Length, "\"stored\"", DateTimeOffset.UnixEpoch)
            : null);
    }
}

/// <summary>Renders "rendition:{width}" (plus "|{watermark}" when given) for any input unless told the input isn't an image.</summary>
internal sealed class FakeImageProcessor : IImageProcessor
{
    public (int Width, int Height)? Dimensions { get; init; }
    public bool Undecodable { get; init; }
    public List<int> RenderedWidths { get; } = [];

    /// <summary>Called as each still rendition starts, to hold it up.</summary>
    public Action<byte[]>? Rendering { get; init; }
    public List<Watermark?> Watermarks { get; } = [];

    public (int Width, int Height)? ReadDimensions(Stream image) => Undecodable ? null : Dimensions;

    /// <summary>What ComputeBlurHash returns for a decodable image.</summary>
    public string BlurHash { get; init; } = "LKO2?U%2Tw=w]~RBVZRi};RPxuwH";

    /// <summary>The header reads, but not the image data.</summary>
    public bool Damaged { get; init; }

    public string? ComputeBlurHash(Stream image) => Undecodable || Damaged ? null : BlurHash;

    /// <summary>What DetectContentType answers for a decodable image.</summary>
    public string ContentType { get; init; } = "image/png";

    public string? DetectContentType(Stream image) => Undecodable ? null : ContentType;

    /// <summary>What ConvertToJpeg returns; null makes the conversion fail.</summary>
    public byte[]? Converted { get; init; } = "converted"u8.ToArray();

    /// <summary>How many images were converted.</summary>
    public int Conversions { get; private set; }

    public byte[]? ConvertToJpeg(byte[] image)
    {
        Conversions++;
        return Undecodable ? null : Converted;
    }

    public List<int> SquareSizes { get; } = [];

    /// <summary>What IsAnimated answers, and whether CreateAnimatedRendition makes anything.</summary>
    public bool Animated { get; init; }
    public List<int> AnimatedWidths { get; } = [];

    public bool IsAnimated(Stream image) => !Undecodable && Animated;

    /// <summary>What EstimateMemory answers, for decoding and for converting.</summary>
    public long Memory { get; init; }
    public long ConversionMemory { get; init; }

    /// <summary>Set to answer by the image's length instead.</summary>
    public Func<long, long>? MemoryByLength { get; init; }

    public long EstimateMemory(Stream image, bool toJpeg = false) => MemoryByLength?.Invoke(image.Length) ?? (toJpeg ? ConversionMemory : Memory);

    /// <summary>How many frames an animated image has.</summary>
    public int Frames { get; init; } = 2;

    public int CountFrames(Stream image) => IsAnimated(image) ? Frames : 1;

    /// <summary>Makes CreateAnimatedRendition give up, as it does past Animation.MaxFrames frames.</summary>
    public bool TooManyFrames { get; init; }

    public byte[]? CreateAnimatedRendition(byte[] image, int width, Watermark? watermark = null)
    {
        if (Undecodable || !Animated || TooManyFrames)
        {
            return null;
        }

        AnimatedWidths.Add(width);
        return System.Text.Encoding.UTF8.GetBytes(watermark is null ? $"animated:{width}" : $"animated:{width}|{watermark.Text}");
    }

    public byte[]? CreateSquare(byte[] image, int size)
    {
        if (Undecodable)
        {
            return null;
        }

        SquareSizes.Add(size);
        return System.Text.Encoding.UTF8.GetBytes($"square:{size}");
    }

    public byte[]? CreateRendition(byte[] image, int width, Watermark? watermark = null)
    {
        if (Undecodable)
        {
            return null;
        }

        Rendering?.Invoke(image);
        RenderedWidths.Add(width);
        Watermarks.Add(watermark);
        return System.Text.Encoding.UTF8.GetBytes(watermark is null ? $"rendition:{width}" : $"rendition:{width}|{watermark.Text}");
    }
}

internal sealed class RecordingRenditionQueue : IRenditionQueue
{
    public List<string> Queued { get; } = [];
    public List<Watermark?> QueuedWatermarks { get; } = [];

    public List<bool> QueuedAnimated { get; } = [];

    public bool TryQueue(string originalKey, Watermark? watermark = null, bool animated = false)
    {
        Queued.Add(originalKey);
        QueuedWatermarks.Add(watermark);
        QueuedAnimated.Add(animated);
        return true;
    }

    public IAsyncEnumerable<RenditionJob> DequeueAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
}

internal sealed class FixedMetadataReader(PhotoExif exif) : IImageMetadataReader
{
    public PhotoExif Read(Stream image) => exif;
}
