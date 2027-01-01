using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.Extensions.Options;
using Studiofed.Web.Options;

namespace Studiofed.Web.Controllers;

/// <summary>The server's name, logo and home page intro, readable by anyone.</summary>
[ApiController]
public sealed class BrandingController(Branding branding, IMediaStorage storage) : ControllerBase
{
    [HttpGet("/api/instance/branding")]
    [AppScope(AppScopes.Read)]
    public async Task<IActionResult> Get(CancellationToken cancellationToken) => Ok(await branding.GetAsync(cancellationToken));

    /// <summary>The current logo. Only the current one is served, so the address can't open other stored objects.</summary>
    [HttpGet("/api/instance/logo/{key}")]
    public async Task<IActionResult> Logo(string key, CancellationToken cancellationToken)
    {
        if (await branding.LogoKeyAsync(cancellationToken) != key || await storage.OpenReadAsync(key, cancellationToken) is not { } media)
        {
            return NotFound();
        }

        Response.RegisterForDispose(media);
        Response.Headers[HeaderNames.CacheControl] = "public, max-age=31536000, immutable";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(media.Content, media.ContentType ?? "image/webp");
    }
}

/// <summary>Changing the branding (ops token or an admin's bearer token).</summary>
[ApiController]
[Route("api/ops/branding")]
public sealed class OpsBrandingController(
    IOpsAuthService opsAuth,
    Branding branding,
    IMediaStorage storage,
    ILogger<OpsBrandingController> logger,
    IImageProcessor? imageProcessor = null,
    IOptions<PostOptions>? postOptions = null) : ControllerBase
{
    /// <summary>The logo is kept as a WebP at most this wide; it's shown far smaller.</summary>
    public const int LogoWidth = 512;

    [HttpPut]
    public async Task<IActionResult> Save([FromBody] BrandingEdit body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var (saved, error) = await branding.SaveAsync(body, cancellationToken);
        return error is null ? Ok(saved) : BadRequest(new { message = error });
    }

    [HttpPost("logo")]
    [TypeFilter<UploadLimitFilter>]
    [RequestSizeLimit(10_000_000)]
    public async Task<IActionResult> UploadLogo([FromForm] IFormFile? file, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (file is null || file.Length <= 0 || !file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { message = "The logo must be an image." });
        }

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancellationToken);
        buffer.Position = 0;
        if (imageProcessor is not null
            && ImageSizes.Problem(imageProcessor, buffer, postOptions?.Value ?? new PostOptions()) is { } problem)
        {
            return BadRequest(new { message = $"The logo {problem}." });
        }

        // Re-encoded, so what's served is always an image we made (never an uploaded SVG or HTML).
        byte[]? logo = null;
        if (imageProcessor is not null)
        {
            var image = buffer.ToArray();
            using var turn = await LargeImages.EnterAsync(imageProcessor, image, LargeImages.RequestPatience, cancellationToken);
            logo = imageProcessor.CreateRendition(image, LogoWidth);
        }

        if (logo is null)
        {
            return BadRequest(new { message = "The logo must be an image." });
        }

        var key = $"{Guid.NewGuid():N}.logo.webp";
        await storage.SaveObjectAsync(key, logo, "image/webp", cancellationToken);
        var previous = await branding.LogoKeyAsync(cancellationToken);
        await branding.SetLogoKeyAsync(key, cancellationToken);
        await DeleteAsync(previous, cancellationToken);
        return Ok(await branding.GetAsync(cancellationToken));
    }

    [HttpDelete("logo")]
    public async Task<IActionResult> RemoveLogo(CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var previous = await branding.LogoKeyAsync(cancellationToken);
        await branding.SetLogoKeyAsync(null, cancellationToken);
        await DeleteAsync(previous, cancellationToken);
        return Ok(await branding.GetAsync(cancellationToken));
    }

    private async Task DeleteAsync(string? key, CancellationToken cancellationToken)
    {
        if (key is null)
        {
            return;
        }

        try
        {
            await storage.DeleteAsync(key, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not delete the replaced logo {Key}", key);
        }
    }
}
