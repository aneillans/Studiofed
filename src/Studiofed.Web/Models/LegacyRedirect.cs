namespace Studiofed.Web.Models;

/// <summary>
/// A page address from a Pixelfed server this one replaced, and where it lives now: /i/web/post/{id} to a photo
/// page, /i/web/profile/{id} to a profile, /storage/m/… to an image. Written by the Pixelfed import and served
/// while Federation:PixelfedCompatibility is on.
/// </summary>
public sealed class LegacyRedirect
{
    /// <summary>The old path, starting with a slash, with no query.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Where it goes now: a path on this server.</summary>
    public string Location { get; set; } = string.Empty;
}
