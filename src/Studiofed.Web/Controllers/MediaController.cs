using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Serves media through the application so that storage addresses are never exposed to clients.
/// </summary>
[AppScopes(Read = AppScopes.Read)]
[ApiController]
public sealed class MediaController(
    IImageRepository imageRepository,
    IUserRepository userRepository,
    IMediaStorage mediaStorage,
    MediaRenditionService renditions,
    IAuthService authService,
    IFollows follows) : ControllerBase
{
    // Browsers keep a post's image for a day. Shared caches (the SPA's nginx, any CDN) recheck after a minute, so a
    // deleted post, or one made followers-only or private, stops being served to new viewers within that minute.
    private const string PostCacheControl = "public, max-age=86400, s-maxage=60";
    private const string PrivateCacheControl = "private, no-store";
    private const string AvatarCacheControl = "public, max-age=300";
    // Browsers keep it for a year; the nginx cache (s-maxage) rechecks after a minute, so a removed picture goes.
    private const string VersionedAvatarCacheControl = "public, max-age=31536000, s-maxage=60, immutable";

    // How long a client should wait before asking again for an image whose watermarked copy couldn't be made.
    private const string RetryAfterSeconds = "30";

    // Only raster formats are served inline. Anything else (including SVG and HTML) is forced to download
    // so uploaded content can never execute in the application origin.
    private static readonly IReadOnlySet<string> InlineContentTypes = ImageFormats.Web;

    /// <summary>
    /// Streams a post's first image. With <paramref name="w"/>, serves a WebP rendition at the next supported width
    /// up instead of the original, falling back to the original when the upload isn't a decodable image; for an
    /// animated image that rendition is its first frame, unless <paramref name="animated"/> asks for the moving one.
    /// A post whose owner watermarks their images is always served watermarked: without <paramref name="w"/> that's
    /// the largest rendition (the largest moving one for an animation), never the clean original: if none can be made,
    /// the answer is 503. Any <c>v</c> query (the watermark's tag) is only for caches.
    /// </summary>
    [HttpGet("/api/media/{postId:guid}")]
    public Task<IActionResult> Get(Guid postId, [FromQuery] int? w, [FromQuery] bool animated, CancellationToken cancellationToken)
        => GetMediaAsync(postId, null, w, animated, cancellationToken);

    /// <summary>Streams one image of a post, as <see cref="Get"/> does for the first.</summary>
    [HttpGet("/api/media/{postId:guid}/{mediaId:guid}")]
    public Task<IActionResult> GetItem(Guid postId, Guid mediaId, [FromQuery] int? w, [FromQuery] bool animated, CancellationToken cancellationToken)
        => GetMediaAsync(postId, mediaId, w, animated, cancellationToken);

    /// <summary>
    /// The file as it was uploaded, for its owner to post anew. Anyone else gets 404, or 401 if their session has ended. Not for apps: it's never watermarked,
    /// and has whatever the file says about where it was taken.
    /// </summary>
    [HttpGet("/api/media/{postId:guid}/{mediaId:guid}/original")]
    public async Task<IActionResult> GetOriginal(Guid postId, Guid mediaId, CancellationToken cancellationToken)
    {
        var authorization = Request.Headers.Authorization.ToString();
        if (AppAuthorizations.IsAppToken(authorization))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Apps can't use this part of the API." });
        }

        var viewer = await authService.GetUserFromBearerTokenAsync(authorization, cancellationToken);
        var post = viewer is null ? null : await imageRepository.FindAsync(postId, cancellationToken);
        return post?.OwnerId == viewer?.Id && post?.Media.FirstOrDefault(x => x.Id == mediaId) is { } media
            ? await StreamAsync(media.ObjectKey, media.ContentType, PrivateCacheControl, cancellationToken)
            : Missing(viewer);
    }

    // For an image that isn't there, or isn't for this viewer. A token that no longer works gets 401, so its owner knows
    // to sign in again. Both cases answer alike, so neither says whether the post exists. Public images never get here
    // for the token's sake: they're served whatever is sent with the request.
    private IActionResult Missing(AuthUser? viewer) =>
        viewer is null && Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? Unauthorized(ApiErrors.Unauthenticated)
            : NotFound();

    private async Task<IActionResult> GetMediaAsync(Guid postId, Guid? mediaId, int? w, bool animated, CancellationToken cancellationToken)
    {
        var post = await imageRepository.FindAsync(postId, cancellationToken);
        var media = mediaId is null ? post?.Cover : post?.Media.FirstOrDefault(x => x.Id == mediaId);
        if (post is null || media is null)
        {
            return Missing(await ViewerAsync(cancellationToken));
        }

        var cacheControl = PostCacheControl;
        if (!post.Visibility.IsLinkReadable())
        {
            // Followers-only media is readable by its owner and approved followers, private media only by its
            // owner, and neither is ever cached by shared caches.
            var viewer = await ViewerAsync(cancellationToken);
            if (!post.Visibility.CanOpen(await follows.AudienceAsync(post.OwnerId, viewer?.Id, cancellationToken)))
            {
                return Missing(viewer);
            }

            cacheControl = PrivateCacheControl;
        }

        var watermark = Watermarks.For(post, Request);
        if (w is > 0 || watermark is not null)
        {
            // Without a width, a watermarked animation is served moving, as the original would be.
            if (media.Animated && (animated || w is not > 0))
            {
                var moving = await renditions.OpenAsync(
                    media.ObjectKey,
                    MediaRenditionService.SnapWidth(w is > 0 ? w.Value : int.MaxValue, animated: true),
                    watermark,
                    animated: true,
                    cancellationToken);
                if (moving is not null)
                {
                    return Stream(moving, media.ObjectKey, null, cacheControl);
                }
            }

            var width = w is > 0 ? MediaRenditionService.SnapWidth(w.Value) : MediaRenditionService.Widths[^1];
            var rendition = await renditions.OpenAsync(media.ObjectKey, width, watermark, cancellationToken: cancellationToken);
            if (rendition is not null)
            {
                return Stream(rendition, media.ObjectKey, null, cacheControl);
            }

            if (watermark is not null)
            {
                return await WithoutWatermarkedCopyAsync(media.ObjectKey, cancellationToken);
            }
        }

        return await StreamAsync(media.ObjectKey, media.ContentType, cacheControl, cancellationToken);
    }

    private Task<AuthUser?> ViewerAsync(CancellationToken cancellationToken) =>
        authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);

    // The owner asked for a watermark, so the original isn't served in its place. Never cached, so the image shows as
    // soon as a copy can be made.
    private async Task<IActionResult> WithoutWatermarkedCopyAsync(string objectKey, CancellationToken cancellationToken)
    {
        using var original = await mediaStorage.OpenReadAsync(objectKey, cancellationToken);
        if (original is null)
        {
            return NotFound();
        }

        Response.Headers[HeaderNames.CacheControl] = "no-store";
        Response.Headers[HeaderNames.RetryAfter] = RetryAfterSeconds;
        return StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    [HttpGet("/api/users/{username}/avatar")]
    public async Task<IActionResult> GetAvatar(string username, CancellationToken cancellationToken)
    {
        var user = await userRepository.FindByUsernameAsync(username, cancellationToken);
        var objectKey = MediaUrls.ExtractAvatarObjectKey(user?.IconUrl);
        if (objectKey is null)
        {
            return NotFound();
        }

        // A versioned address (?v=, from MediaUrls.ResolveAvatarUrl) names one picture, so it can be kept for a year.
        var cacheControl = Request.Query.ContainsKey("v") ? VersionedAvatarCacheControl : AvatarCacheControl;

        // ?size=small asks for the 200px copy; an avatar stored before there was one only has the large picture.
        if (string.Equals(Request.Query["size"], "small", StringComparison.Ordinal)
            && Avatars.SmallKey(objectKey) is { } smallKey
            && await mediaStorage.OpenReadAsync(smallKey, cancellationToken) is { } small)
        {
            return Stream(small, smallKey, null, cacheControl);
        }

        return await StreamAsync(objectKey, null, cacheControl, cancellationToken);
    }

    /// <summary>A user's profile header. Cached like an avatar: for good when the address is versioned (?v=).</summary>
    [HttpGet("/api/users/{username}/header")]
    public async Task<IActionResult> GetHeader(string username, CancellationToken cancellationToken)
    {
        var user = await userRepository.FindByUsernameAsync(username, cancellationToken);
        var objectKey = MediaUrls.ExtractAvatarObjectKey(user?.ImageUrl);
        if (objectKey is null)
        {
            return NotFound();
        }

        var cacheControl = Request.Query.ContainsKey("v") ? VersionedAvatarCacheControl : AvatarCacheControl;
        return await StreamAsync(objectKey, "image/webp", cacheControl, cancellationToken);
    }

    private async Task<IActionResult> StreamAsync(string objectKey, string? fallbackContentType, string cacheControl, CancellationToken cancellationToken)
    {
        var media = await mediaStorage.OpenReadAsync(objectKey, cancellationToken);
        return media is null ? NotFound() : Stream(media, objectKey, fallbackContentType, cacheControl);
    }

    private FileStreamResult Stream(MediaObject media, string objectKey, string? fallbackContentType, string cacheControl)
    {
        Response.RegisterForDispose(media);

        var contentType = NormalizeContentType(media.ContentType ?? fallbackContentType);
        var inline = InlineContentTypes.Contains(contentType);

        Response.Headers[HeaderNames.CacheControl] = cacheControl;
        Response.Headers["X-Content-Type-Options"] = "nosniff";

        EntityTagHeaderValue.TryParse(media.ETag, out var entityTag);

        return new FileStreamResult(media.Content, inline ? contentType : "application/octet-stream")
        {
            FileDownloadName = inline ? null : Path.GetFileName(objectKey),
            LastModified = media.LastModified,
            EntityTag = entityTag
        };
    }

    private static string NormalizeContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return "application/octet-stream";
        }

        var separator = contentType.IndexOf(';');
        return (separator >= 0 ? contentType[..separator] : contentType).Trim().ToLowerInvariant();
    }
}
