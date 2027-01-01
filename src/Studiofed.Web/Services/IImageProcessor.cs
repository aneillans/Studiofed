using Studiofed.Web.Models;
namespace Studiofed.Web.Services;

/// <summary>Reads and makes images. Large ones take turns: callers that decode take one first, see <see cref="LargeImages"/>.</summary>
public interface IImageProcessor
{
    /// <summary>Display width and height after EXIF orientation, read from the header only. Null when the data isn't a decodable image.</summary>
    (int Width, int Height)? ReadDimensions(Stream image);

    /// <summary>
    /// A WebP at most <paramref name="width"/> pixels wide, never upscaled, rotated upright, keeping only the colour
    /// profile (EXIF, XMP and IPTC are dropped). With <paramref name="watermark"/>, the text is drawn in a dark band
    /// along the bottom. Null when the data isn't a decodable image.
    /// </summary>
    byte[]? CreateRendition(byte[] image, int width, Watermark? watermark = null);

    /// <summary>Whether the image is a GIF or WebP with more than one frame. Reads the header only.</summary>
    bool IsAnimated(Stream image);

    /// <summary>
    /// Roughly how much memory decoding the image takes, in bytes, from its header; with <paramref name="toJpeg"/>,
    /// how much <see cref="ConvertToJpeg"/> does. 0 when it's streamed, or can't be read.
    /// </summary>
    long EstimateMemory(Stream image, bool toJpeg = false);

    /// <summary>How many frames a GIF or WebP has; 1 for any other image, or one that can't be read. Reads the header only.</summary>
    int CountFrames(Stream image);

    /// <summary>
    /// An animated WebP at most <paramref name="width"/> pixels wide, never upscaled, with every frame watermarked
    /// when <paramref name="watermark"/> is given. Null when the image isn't animated, has more than
    /// <see cref="Animation.MaxFrames"/> frames, or can't be decoded; the caller then uses a still rendition.
    /// </summary>
    byte[]? CreateAnimatedRendition(byte[] image, int width, Watermark? watermark = null);

    /// <summary>
    /// A square WebP at most <paramref name="size"/> pixels a side, cropped from the centre, never upscaled, rotated
    /// upright and keeping only the colour profile. An animated GIF or WebP stays animated. Null when the data isn't a
    /// decodable image.
    /// </summary>
    byte[]? CreateSquare(byte[] image, int size);

    /// <summary>The image's BlurHash (4×4 components, upright). Null when the data isn't a decodable image.</summary>
    string? ComputeBlurHash(Stream image);

    /// <summary>
    /// The media type of the format the data decodes as (image/jpeg, image/png, image/gif, image/webp, image/avif …),
    /// from its header, whatever the upload claimed. Null when it isn't a decodable image.
    /// </summary>
    string? DetectContentType(Stream image);

    /// <summary>
    /// A JPEG of an image browsers can't show (HEIC, TIFF): the first page, rotated upright, in 8-bit RGB or grey, with
    /// transparency flattened onto white. The colour profile and EXIF/XMP metadata are kept, CMYK is converted to sRGB.
    /// Null when the data isn't a decodable image.
    /// </summary>
    byte[]? ConvertToJpeg(byte[] image);
}
