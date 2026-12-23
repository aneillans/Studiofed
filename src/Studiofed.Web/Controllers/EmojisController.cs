using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>Custom emoji, readable by anyone: Mastodon's list, their images and their ActivityPub objects.</summary>
[ApiController]
public sealed class EmojisController(CustomEmojis emojis, IMediaStorage storage, PublicUrls urls) : ControllerBase
{
    /// <summary>This server's emojis for a picker, as Mastodon lists them.</summary>
    [HttpGet("/api/v1/custom_emojis")]
    [AppScope(AppScopes.Read)]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => Ok((await emojis.ListedAsync(cancellationToken)).Select(x => CustomEmojis.ToMastodon(urls, Request, x)));

    /// <summary>An emoji's image or its still copy. Only its current ones are served, so the address can't open other stored objects.</summary>
    [HttpGet("/api/media/emoji/{id:guid}/{key}")]
    public async Task<IActionResult> Image(Guid id, string key, CancellationToken cancellationToken)
    {
        var emoji = await emojis.FindAsync(id, cancellationToken);
        if (emoji is null || (key != emoji.ImageKey && key != emoji.StaticKey) || await storage.OpenReadAsync(key, cancellationToken) is not { } media)
        {
            return NotFound();
        }

        Response.RegisterForDispose(media);
        Response.Headers[HeaderNames.CacheControl] = "public, max-age=31536000, immutable";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(media.Content, key == emoji.ImageKey ? emoji.ContentType! : "image/webp");
    }

    /// <summary>One of this server's emojis as an ActivityPub object.</summary>
    [HttpGet("/emojis/{id:guid}")]
    public async Task<IActionResult> Object(Guid id, CancellationToken cancellationToken)
    {
        var emoji = await emojis.FindAsync(id, cancellationToken);
        return emoji is null || emoji.Domain.Length > 0
            ? NotFound()
            : new JsonResult(ActivityPubJson.Document(CustomEmojis.ToActivityPub(urls, Request, emoji))) { ContentType = "application/activity+json" };
    }
}

/// <summary>Managing custom emoji (ops token or an admin's bearer token).</summary>
[ApiController]
[Route("api/ops/emojis")]
public sealed class OpsEmojisController(IOpsAuthService opsAuth, CustomEmojis emojis) : ControllerBase
{
    /// <summary>A page of this server's emojis, or with <c>remote=true</c> the ones seen from others.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] bool remote = false, [FromQuery] string? shortcode = null, [FromQuery] string? domain = null, [FromQuery] int page = 1, CancellationToken cancellationToken = default)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var (items, localCodes, hasMore) = await emojis.ListAsync(remote, shortcode, domain, page, cancellationToken);
        return Ok(new { items = items.Select(x => ToResponse(x, localCodes.Contains(x.Shortcode))), hasMore });
    }

    [HttpPost]
    [RequestSizeLimit(1_000_000)]
    public async Task<IActionResult> Create([FromForm] IFormFile? file, [FromForm] string? shortcode, [FromForm] string? category, [FromForm] bool visibleInPicker = true, CancellationToken cancellationToken = default)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (file is null)
        {
            return BadRequest(new { message = "Choose an image." });
        }

        await using var stream = file.OpenReadStream();
        var (emoji, error) = await emojis.CreateAsync(shortcode, await CustomEmojis.ReadAsync(stream, cancellationToken), category, visibleInPicker, cancellationToken);
        return emoji is null ? BadRequest(new { message = error }) : StatusCode(StatusCodes.Status201Created, ToResponse(emoji, hasLocal: true));
    }

    /// <summary>Enables or disables an emoji, lists or unlists it in the picker, or moves it to a category (blank for none).</summary>
    [HttpPatch("{id:guid}")]
    public Task<IActionResult> Update(Guid id, [FromBody] EmojiEdit body, CancellationToken cancellationToken)
        => WithAsync(id, async emoji => await emojis.UpdateAsync(emoji, body.Disabled, body.VisibleInPicker, body.Category, cancellationToken) is { } error
            ? BadRequest(new { message = error })
            : Ok(ToResponse(emoji, hasLocal: emoji.Domain.Length == 0)), cancellationToken);

    /// <summary>Copies another server's emoji to this server's own.</summary>
    [HttpPost("{id:guid}/copy")]
    public Task<IActionResult> Copy(Guid id, CancellationToken cancellationToken)
        => WithAsync(id, async remote =>
        {
            var (copy, error) = await emojis.CopyAsync(remote, cancellationToken);
            return copy is null ? BadRequest(new { message = error }) : Ok(ToResponse(copy, hasLocal: true));
        }, cancellationToken);

    [HttpDelete("{id:guid}")]
    public Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        => WithAsync(id, async emoji =>
        {
            await emojis.DeleteAsync(emoji, cancellationToken);
            return NoContent();
        }, cancellationToken);

    private async Task<IActionResult> WithAsync(Guid id, Func<CustomEmoji, Task<IActionResult>> action, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        return await emojis.FindAsync(id, cancellationToken) is { } emoji ? await action(emoji) : NotFound();
    }

    // url is null while another server's image waits to be fetched. hasLocal: this server has one with that shortcode.
    private static object ToResponse(CustomEmoji emoji, bool hasLocal) => new
    {
        emoji.Id,
        emoji.Shortcode,
        domain = emoji.Domain.Length == 0 ? null : emoji.Domain,
        emoji.Url,
        emoji.StaticUrl,
        emoji.Category,
        emoji.VisibleInPicker,
        emoji.Disabled,
        hasLocal,
        emoji.CreatedUtc
    };
}

public sealed record EmojiEdit(bool? Disabled = null, bool? VisibleInPicker = null, string? Category = null);
