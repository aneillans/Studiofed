namespace Studiofed.Web.Services;

/// <summary>The image formats posts can be made of: those every browser shows inline.</summary>
public static class ImageFormats
{
    public static readonly IReadOnlySet<string> Web = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/png",
        "image/gif",
        "image/webp",
        "image/avif"
    };

    /// <summary>The file extension a stored original gets for <paramref name="contentType"/>.</summary>
    public static string Extension(string contentType) => contentType.ToLowerInvariant() switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "image/avif" => ".avif",
        _ => ".bin"
    };
}
