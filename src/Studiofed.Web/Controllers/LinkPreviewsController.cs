using Microsoft.AspNetCore.Mvc;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Link previews for pages of the web app: the &lt;head&gt; tags the SPA's nginx includes in each page it serves
/// (OpenGraph, Twitter card, oEmbed discovery), and the oEmbed endpoint those point at.
/// </summary>
[ApiController]
public sealed class LinkPreviewsController(LinkPreviews previews) : ControllerBase
{
    // Short, so an edited caption or a post made followers-only stops showing soon after.
    private const string CacheControl = "public, max-age=60";

    /// <summary>The head tags for the page at <paramref name="path"/> (e.g. <c>/@alice</c>, <c>/photo/{id}</c>).</summary>
    [HttpGet("/api/embed/head/{**path}")]
    [HttpGet("/api/embed/head")]
    [AppScope(AppScopes.Read)]
    public async Task<IActionResult> Head(string? path, CancellationToken cancellationToken)
    {
        var preview = await previews.ForPathAsync(Request, path, cancellationToken);
        Response.Headers.CacheControl = CacheControl;
        return Content(previews.Render(preview, Request), "text/html; charset=utf-8");
    }

    /// <summary>oEmbed (https://oembed.com) for links to posts and profiles. JSON only.</summary>
    [HttpGet("/api/oembed")]
    [AppScope(AppScopes.Read)]
    public async Task<IActionResult> OEmbed([FromQuery] string? url, [FromQuery] string? format, [FromQuery] int? maxwidth, CancellationToken cancellationToken)
    {
        if (format is not null && !string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status501NotImplemented);
        }

        var result = await previews.OEmbedAsync(Request, url, maxwidth, cancellationToken);
        if (result is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = CacheControl;
        return new JsonResult(result) { ContentType = "application/json+oembed" };
    }
}
