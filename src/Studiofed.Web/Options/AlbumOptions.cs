namespace Studiofed.Web.Options;

public sealed class AlbumOptions
{
    public const string SectionName = "Albums";

    /// <summary>The most posts an album the owner fills by hand can hold: 1000, Pixelfed's default for a collection.</summary>
    public int MaxPosts { get; set; } = 1000;
}
