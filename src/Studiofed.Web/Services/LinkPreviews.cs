using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>An image a link preview shows: an absolute URL, with its size when known.</summary>
public sealed record PreviewImage(string Url, string? Alt, int? Width, int? Height);

/// <summary>
/// What a link to one of this server's pages should look like when pasted elsewhere: OpenGraph and Twitter card
/// tags, and an oEmbed link, for the page's &lt;head&gt;.
/// </summary>
public sealed record LinkPreview(
    string Title,
    string Description,
    string Url,
    string Type,
    PreviewImage? Image,
    bool NoIndex = false,
    string? AuthorName = null,
    string? AuthorUrl = null,
    string? OEmbedType = null,
    string SiteName = Branding.DefaultName)
{
    /// <summary>Whether <see cref="LinkPreviews.OEmbedAsync"/> has something for this page.</summary>
    public bool HasOEmbed => OEmbedType is not null;
}

/// <summary>
/// Link previews for public profiles (<c>/@name</c>), posts (<c>/photo/{id}</c>) and albums
/// (<c>/@name/albums/{id}</c>). Anything else, and anything a signed-out visitor couldn't open (followers-only and
/// private posts, albums with none of their posts visible, suspended or deleted accounts), gets the
/// server's own preview, so a link never shows more than its page would.
/// </summary>
public sealed partial class LinkPreviews(IImageRepository images, IUserRepository users, Albums albums, PublicUrls urls, Branding? branding = null)
{
    public const string SiteDescription = "Gallery-first photography on the fediverse.";

    /// <summary>The width of the image a post's preview links to (a rendition, never the original).</summary>
    public const int ImageWidth = 1600;

    private const int MaxDescription = 300;

    public async Task<LinkPreview> ForPathAsync(HttpRequest request, string? path, CancellationToken cancellationToken = default)
    {
        path = "/" + (path ?? string.Empty).Split('?', '#')[0].Trim('/');
        var siteName = branding is null ? Branding.DefaultName : await branding.NameAsync(cancellationToken);
        var preview = await PostAsync(request, path, cancellationToken)
            ?? await ProfileAsync(request, path, cancellationToken)
            ?? await AlbumAsync(request, path, cancellationToken)
            ?? Site(request, path, siteName);
        return preview with { SiteName = siteName };
    }

    /// <summary>
    /// The oEmbed response for a link to a post (type <c>photo</c>, or <c>link</c> when it's sensitive), profile or
    /// album (<c>link</c>, with a thumbnail), or null when the URL isn't one of this server's previewable pages.
    /// </summary>
    public async Task<Dictionary<string, object>?> OEmbedAsync(HttpRequest request, string? url, int? maxWidth, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target)
            || !Uri.TryCreate(urls.Base(request), UriKind.Absolute, out var self)
            || !string.Equals(target.Authority, self.Authority, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var preview = await ForPathAsync(request, Uri.UnescapeDataString(target.AbsolutePath), cancellationToken);
        if (!preview.HasOEmbed)
        {
            return null;
        }

        var result = new Dictionary<string, object>
        {
            ["version"] = "1.0",
            ["type"] = "link",
            ["title"] = preview.Title,
            ["provider_name"] = preview.SiteName,
            ["provider_url"] = urls.Base(request) + "/",
            ["cache_age"] = 3600
        };
        if (preview.AuthorName is not null)
        {
            result["author_name"] = preview.AuthorName;
            result["author_url"] = preview.AuthorUrl!;
        }

        if (preview.Image is { Width: { } width, Height: { } height } image)
        {
            // A smaller maxwidth gets a smaller rendition; the image keeps its shape.
            var (w, h) = maxWidth is > 0 && maxWidth < width ? Scale(width, height, maxWidth.Value) : (width, height);
            var photo = preview.OEmbedType == "photo";
            var key = photo ? "url" : "thumbnail_url";
            result[key] = w == width ? image.Url : WithWidth(image.Url, MediaRenditionService.SnapWidth(w));
            if (photo)
            {
                result["type"] = "photo";
                result["width"] = w;
                result["height"] = h;
            }
            else
            {
                result["thumbnail_width"] = w;
                result["thumbnail_height"] = h;
            }
        }

        return result;
    }

    /// <summary>The tags for the page's &lt;head&gt;, HTML-escaped.</summary>
    public string Render(LinkPreview preview, HttpRequest request)
    {
        var html = new StringBuilder();
        void Meta(string attribute, string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                html.Append(CultureInfo.InvariantCulture, $"<meta {attribute}=\"{name}\" content=\"{Encode(value)}\" />\n");
            }
        }

        var siteName = preview.SiteName;
        html.Append(CultureInfo.InvariantCulture, $"<title>{Encode(preview.Title == siteName ? $"{siteName} — gallery-first photography" : $"{preview.Title} · {siteName}")}</title>\n");
        // The web app reads its name from here before the rest of the branding has loaded.
        Meta("name", "application-name", siteName);
        Meta("name", "description", preview.Description);
        if (preview.NoIndex)
        {
            Meta("name", "robots", "noindex");
        }

        Meta("property", "og:site_name", siteName);
        Meta("property", "og:type", preview.Type);
        Meta("property", "og:title", preview.Title);
        Meta("property", "og:description", preview.Description);
        Meta("property", "og:url", preview.Url);
        if (preview.Image is { } image)
        {
            Meta("property", "og:image", image.Url);
            Meta("property", "og:image:alt", image.Alt);
            Meta("property", "og:image:width", image.Width?.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Meta("property", "og:image:height", image.Height?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        Meta("name", "twitter:card", preview.Type != "profile" && preview.Image is not null ? "summary_large_image" : "summary");
        Meta("name", "twitter:title", preview.Title);
        Meta("name", "twitter:description", preview.Description);
        Meta("name", "twitter:image", preview.Image?.Url);
        Meta("name", "twitter:image:alt", preview.Image?.Alt);
        if (preview.HasOEmbed)
        {
            var oembed = urls.Absolute(request, $"/api/oembed?format=json&url={Uri.EscapeDataString(preview.Url)}");
            html.Append(CultureInfo.InvariantCulture, $"<link rel=\"alternate\" type=\"application/json+oembed\" href=\"{Encode(oembed)}\" title=\"{Encode(preview.Title)}\" />\n");
        }

        html.Append(CultureInfo.InvariantCulture, $"<link rel=\"canonical\" href=\"{Encode(preview.Url)}\" />\n");
        return html.ToString();
    }

    private async Task<LinkPreview?> PostAsync(HttpRequest request, string path, CancellationToken cancellationToken)
    {
        var match = PostPath().Match(path);
        if (!match.Success || !Guid.TryParse(match.Groups[1].Value, out var id))
        {
            return null;
        }

        var post = await images.FindAsync(id, cancellationToken);
        if (post?.Owner is not { IsActive: true } owner || !post.Visibility.IsLinkReadable())
        {
            return null;
        }

        var handle = Handle(request, owner);
        var name = string.IsNullOrWhiteSpace(owner.DisplayName) ? owner.Username : owner.DisplayName.Trim();
        var hidden = post.Sensitive || !string.IsNullOrWhiteSpace(post.ContentWarning);
        var description = hidden
            ? string.IsNullOrWhiteSpace(post.ContentWarning) ? "Sensitive content" : $"Content warning: {post.ContentWarning.Trim()}"
            : Shorten(post.Caption);
        if (string.IsNullOrEmpty(description))
        {
            description = post.Media.Count > 1 ? $"{post.Media.Count} photos by {name}" : $"A photo by {name}";
        }

        var image = CoverImage(request, post);

        return new LinkPreview(
            $"{name} ({handle})",
            description,
            urls.Absolute(request, $"/photo/{post.Id}"),
            "article",
            image,
            NoIndex: post.Visibility == PostVisibility.Unlisted,
            AuthorName: $"{name} ({handle})",
            AuthorUrl: ProfileUrl(request, owner),
            OEmbedType: image is null ? "link" : "photo");
    }

    private async Task<LinkPreview?> ProfileAsync(HttpRequest request, string path, CancellationToken cancellationToken)
    {
        var match = ProfilePath().Match(path);
        if (!match.Success || match.Groups[2].Success && !urls.IsLocalHost(match.Groups[2].Value, request))
        {
            return null;
        }

        var user = await users.FindByUsernameAsync(match.Groups[1].Value, cancellationToken);
        if (user is not { IsActive: true })
        {
            return null;
        }

        var handle = Handle(request, user);
        var name = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName.Trim();
        var avatar = MediaUrls.ResolveAvatarUrl(user.Username, user.IconUrl);
        return new LinkPreview(
            $"{name} ({handle})",
            Shorten(user.Summary) is { Length: > 0 } bio ? bio : $"Photos by {name}",
            ProfileUrl(request, user),
            "profile",
            avatar is null ? null : new PreviewImage(MediaUrls.IsExternal(avatar) ? avatar : urls.Absolute(request, avatar), name, null, null),
            AuthorName: $"{name} ({handle})",
            AuthorUrl: ProfileUrl(request, user),
            OEmbedType: "link");
    }

    private async Task<LinkPreview?> AlbumAsync(HttpRequest request, string path, CancellationToken cancellationToken)
    {
        var match = AlbumPath().Match(path);
        if (!match.Success || match.Groups[2].Success && !urls.IsLocalHost(match.Groups[2].Value, request)
            || !Guid.TryParse(match.Groups[3].Value, out var id))
        {
            return null;
        }

        var album = await albums.FindAsync(id, cancellationToken);
        if (album?.Owner is not { IsActive: true } owner || !string.Equals(owner.Username, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // As on the profile, an album with nothing a signed-out visitor can see isn't shown.
        var view = await albums.ViewAsync(album, PostAudience.Anyone, cancellationToken);
        if (view.PostCount == 0)
        {
            return null;
        }

        var handle = Handle(request, owner);
        var name = string.IsNullOrWhiteSpace(owner.DisplayName) ? owner.Username : owner.DisplayName.Trim();
        var count = view.PostCount == 1 ? "1 post" : $"{view.PostCount} posts";
        var title = string.IsNullOrWhiteSpace(album.Title) ? "Album" : album.Title.Trim();
        return new LinkPreview(
            $"{title} · {name} ({handle})",
            Shorten(album.Description) is { Length: > 0 } description ? description : $"An album of {count} by {name}",
            urls.Absolute(request, $"/@{owner.Username}/albums/{album.Id}"),
            "website",
            view.Cover is null ? null : CoverImage(request, view.Cover),
            AuthorName: $"{name} ({handle})",
            AuthorUrl: ProfileUrl(request, owner),
            OEmbedType: "link");
    }

    // A post's first image as a 1600px rendition (watermarked, as the post shows it). Sensitive posts and posts with
    // a content warning have none: other sites put a preview in front of people without the warning.
    private PreviewImage? CoverImage(HttpRequest request, ImagePost post)
    {
        if (post.Sensitive || !string.IsNullOrWhiteSpace(post.ContentWarning) || post.Cover is not { } cover)
        {
            return null;
        }

        var (width, height) = cover is { Width: > 0, Height: > 0 } ? Scale(cover.Width.Value, cover.Height.Value, ImageWidth) : ((int?)null, (int?)null);
        return new PreviewImage(
            WithWidth(urls.Absolute(request, MediaUrls.PostMedia(post.Id, cover.Id)), ImageWidth),
            string.IsNullOrWhiteSpace(cover.AltText) ? null : Shorten(cover.AltText),
            width,
            height);
    }

    private LinkPreview Site(HttpRequest request, string path, string siteName)
        => new(siteName, SiteDescription, urls.Absolute(request, path == "/" ? "/" : path), "website", null);

    private string Handle(HttpRequest request, LocalUser user) => $"@{user.Username}@{urls.HandleDomain(request)}";

    private string ProfileUrl(HttpRequest request, LocalUser user) => urls.Absolute(request, $"/@{user.Username}");

    private static (int, int) Scale(int width, int height, int maxWidth)
        => width <= maxWidth ? (width, height) : (maxWidth, Math.Max(1, (int)Math.Round(height * (double)maxWidth / width)));

    private static string WithWidth(string url, int width)
        => $"{url.Split('?')[0]}?w={width}";

    // Captions and bios are plain text: on one line, and short.
    private static string Shorten(string? text)
    {
        var flat = Whitespace().Replace(text ?? string.Empty, " ").Trim();
        return flat.Length <= MaxDescription ? flat : flat[..(MaxDescription - 1)].TrimEnd() + "…";
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    [GeneratedRegex(@"^/photo/([0-9a-fA-F-]{36})$")]
    private static partial Regex PostPath();

    [GeneratedRegex(@"^/@([A-Za-z0-9_]+)(?:@([^/@]+))?$")]
    private static partial Regex ProfilePath();

    [GeneratedRegex(@"^/@([A-Za-z0-9_]+)(?:@([^/@]+))?/albums/([0-9a-fA-F-]{36})$")]
    private static partial Regex AlbumPath();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
