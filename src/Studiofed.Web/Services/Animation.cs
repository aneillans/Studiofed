namespace Studiofed.Web.Services;

/// <summary>Which images libvips can load with all their frames, and how many frames it's asked to hold.</summary>
public static class Animation
{
    /// <summary>More frames than this and only the first is kept: every frame is held in memory while it's resized.</summary>
    public const int MaxFrames = 500;

    /// <summary>Whether the data is a GIF or a WebP, the formats that can be animated.</summary>
    public static bool IsAnimatable(ReadOnlySpan<byte> image)
        => image.StartsWith("GIF8"u8)
           || (image.Length >= 12 && image.StartsWith("RIFF"u8) && image[8..12].SequenceEqual("WEBP"u8));

    /// <summary>libvips load options that keep every frame. Other loaders reject the option, so it's only given to GIF and WebP.</summary>
    public static string LoadOptions(ReadOnlySpan<byte> image) => IsAnimatable(image) ? "[n=-1]" : "";
}
