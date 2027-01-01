using Microsoft.AspNetCore.Mvc;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Mastodon's media uploads (docs.joinmastodon.org/methods/media): an app uploads each image, then posts them by id
/// with POST /api/v1/statuses. Images only. Until it's posted, an upload is served to its owner's app at an address
/// made from its id, which only the app knows. See <see cref="MediaUploads"/>. Uploading needs Mastodon's write:media,
/// which can't post or change posts, or write:posts.
/// </summary>
[AppScopes(Read = AppScopes.WriteMedia, Write = AppScopes.WriteMedia)]
[ApiController]
public sealed class MastodonMediaController(IAuthService authService, MediaUploads uploads, IMediaStorage storage, PublicUrls urls) : ControllerBase
{
    [HttpPost("/api/v2/media")]
    [HttpPost("/api/v1/media")]
    [TypeFilter<UploadLimitFilter>]
    [AppScope(AppScopes.WriteMedia, AppScopes.WritePosts)]
    [RequestSizeLimit(PostOptions.MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = PostOptions.MaxRequestBytes)]
    public async Task<IActionResult> Upload([FromForm] IFormFile? file, [FromForm] string? description, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        if (file is null)
        {
            return MastodonErrors.Unprocessable("Validation failed: File can't be blank.");
        }

        var (media, error) = await uploads.UploadAsync(viewer.Id, file, description, cancellationToken);
        return media is null ? MastodonErrors.Unprocessable($"Validation failed: {error}") : Ok(Attachment(media));
    }

    [HttpGet("/api/v1/media/{id:guid}")]
    [AppScope(AppScopes.WriteMedia, AppScopes.WritePosts)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var media = await uploads.FindAsync(viewer.Id, id, cancellationToken);
        return media is null ? MastodonErrors.NotFound() : Ok(Attachment(media));
    }

    /// <summary>Sets a waiting upload's alt text (<c>description</c>). A focal point is accepted and ignored.</summary>
    [HttpPut("/api/v1/media/{id:guid}")]
    [AppScope(AppScopes.WriteMedia, AppScopes.WritePosts)]
    public async Task<IActionResult> Update(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var media = await uploads.FindAsync(viewer.Id, id, cancellationToken);
        if (media is null)
        {
            return MastodonErrors.NotFound();
        }

        var description = (await MastodonParameters.ReadAsync(Request, cancellationToken)).Values.GetValueOrDefault("description");
        return await uploads.DescribeAsync(media, description, cancellationToken)
            ? Ok(Attachment(media))
            : MastodonErrors.Unprocessable($"Validation failed: Description must be at most {PostLimits.MaxAltTextLength} characters.");
    }

    /// <summary>A waiting upload's file, for its owner's app to show before it's posted.</summary>
    [HttpGet("/api/v1/media/{id:guid}/file")]
    [AppScope(AppScopes.Read, AppScopes.WriteMedia, AppScopes.WritePosts)]
    public async Task<IActionResult> PendingFile(Guid id, CancellationToken cancellationToken)
    {
        var media = await uploads.FindAnyAsync(id, cancellationToken);
        var stored = media is null ? null : await storage.OpenReadAsync(media.ObjectKey, cancellationToken);
        if (stored is null)
        {
            return MastodonErrors.NotFound();
        }

        // Only the image types browsers show are served inline, and never sniffed as anything else: without an image
        // processor the stored type is what the app declared.
        Response.Headers.CacheControl = "private, max-age=3600";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.RegisterForDispose(stored);
        return ImageFormats.Web.Contains(media!.ContentType)
            ? File(stored.Content, media.ContentType)
            : File(stored.Content, "application/octet-stream", media.FileName);
    }

    private object Attachment(PendingMedia media)
    {
        var url = urls.Absolute(Request, $"/api/v1/media/{media.Id}/file");
        return new
        {
            id = media.Id.ToString(),
            type = "image",
            url,
            preview_url = url,
            remote_url = (string?)null,
            meta = media.Width is > 0 && media.Height is > 0
                ? new { original = new { width = media.Width, height = media.Height, size = $"{media.Width}x{media.Height}", aspect = (double)media.Width.Value / media.Height.Value } }
                : null,
            description = media.Description,
            blurhash = media.BlurHash
        };
    }
}
