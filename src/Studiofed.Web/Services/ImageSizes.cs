using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>How large an uploaded picture can be, read from its header before anything decodes it.</summary>
public static class ImageSizes
{
    /// <summary>
    /// The most pixels in all the frames of an animation together. Frames are decoded one after another, so this
    /// bounds time where Posts:MaxPixels, which each frame is held to, bounds memory.
    /// </summary>
    public const long MaxAnimationPixels = 1_000_000_000;

    /// <summary>
    /// Why a picture is too large, to follow its name ("has more than 120 megapixels"), or null when it isn't. Null
    /// too when it can't be read as an image, which the caller finds out by its own checks. <paramref name="toJpeg"/> is
    /// for one that will be converted, which takes more memory.
    /// </summary>
    public static string? Problem(IImageProcessor processor, Stream image, PostOptions limits, bool toJpeg = false)
    {
        if (processor.ReadDimensions(image) is not { } size)
        {
            return null;
        }

        var pixels = (long)size.Width * size.Height;
        if (pixels > limits.MaxPixels)
        {
            return $"has more than {limits.MaxPixels / 1_000_000.0:0.#} megapixels";
        }

        image.Position = 0;
        if (processor.EstimateMemory(image, toJpeg) > limits.MaxDecodeBytes)
        {
            return "takes too much memory to open; try a smaller copy, or an ordinary JPEG";
        }

        image.Position = 0;
        var frames = processor.CountFrames(image);
        // Past MaxFrames only the first frame is ever decoded.
        return frames <= Animation.MaxFrames && pixels * frames > MaxAnimationPixels
            ? $"has more than {MaxAnimationPixels / 1_000_000} megapixels across its {frames} frames"
            : null;
    }
}
