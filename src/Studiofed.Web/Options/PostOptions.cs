namespace Studiofed.Web.Options;

/// <summary>Limits on what a post can hold. Posts from other servers aren't held to these.</summary>
public sealed class PostOptions
{
    public const string SectionName = "Posts";

    /// <summary>Requests can carry this many bytes at most, whatever the settings below allow.</summary>
    public const long MaxRequestBytes = 256L * 1024 * 1024;

    public int MaxImagesPerPost { get; set; } = 10;

    /// <summary>The largest single image accepted, in bytes.</summary>
    public long MaxFileBytes { get; set; } = 20_000_000;

    /// <summary>
    /// How many images an account can upload in half an hour, its profile pictures included, counted by each replica on
    /// its own. 0 for no limit.
    /// </summary>
    public int UploadsPerHalfHour { get; set; } = 100;

    /// <summary>
    /// The most pixels in a single image (in each frame, for an animation). Profile pictures and the logo are held to
    /// it too. A small file can hold a very large picture, and decoding takes up to about 9 bytes of memory a pixel.
    /// </summary>
    public long MaxPixels { get; set; } = 120_000_000;

    /// <summary>
    /// The most memory decoding a single image may take, in bytes, estimated from its header (see
    /// <see cref="Services.LargeImages.WorkingBytes"/>). It applies wherever <see cref="MaxPixels"/> does. Ordinary JPEG
    /// and PNG files are streamed and never reach it; 10-bit AVIF reaches the default at about 71 megapixels. Keep it
    /// well under the memory the server has.
    /// </summary>
    public long MaxDecodeBytes { get; set; } = 1_000_000_000;
}
