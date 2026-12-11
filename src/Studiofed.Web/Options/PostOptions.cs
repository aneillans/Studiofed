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
}
