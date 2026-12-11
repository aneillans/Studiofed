using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// The watermark on a post's images: its licence (unless the owner turned that off) and, if the owner chose, their
/// handle, placed and drawn as the owner set. Images are served with it burnt in; the stored originals stay clean,
/// so a change of licence or setting only needs new renditions, which are told apart by <see cref="Watermark.Tag"/>.
/// </summary>
public static class Watermarks
{
    /// <summary>The watermark for <paramref name="post"/>, owned by <paramref name="owner"/>; null for none.</summary>
    public static Watermark? For(ImagePost post, LocalUser? owner, string handleDomain)
    {
        if (owner is null)
        {
            return null;
        }

        var parts = new List<string>(2);
        if (owner.WatermarkHandle)
        {
            parts.Add($"@{owner.Username}@{handleDomain}");
        }

        if (owner.WatermarkLicense)
        {
            parts.Add(post.License.Info().Label);
        }

        return parts.Count == 0
            ? null
            : new Watermark(string.Join("  ·  ", parts), owner.WatermarkPosition, owner.WatermarkStyle, owner.WatermarkSize);
    }

    /// <summary>The watermark for a post as served for <paramref name="request"/> (its Owner must be loaded).</summary>
    public static Watermark? For(ImagePost post, HttpRequest request) => For(post, post.Owner, HandleDomain(request));

    /// <summary>The domain in handles: Federation:HandleDomain or PublicBaseUrl's host when configured, else the request's host.</summary>
    public static string HandleDomain(HttpRequest request)
        => request.HttpContext.RequestServices?.GetService<PublicUrls>()?.HandleDomain(request) ?? request.Host.Host;

    /// <summary>A post image's URL with its watermark tag (?v=), so a new licence or watermark setting means a new URL.</summary>
    public static string Versioned(string url, Watermark? watermark) => watermark is null ? url : $"{url}?v={watermark.Tag}";
}
