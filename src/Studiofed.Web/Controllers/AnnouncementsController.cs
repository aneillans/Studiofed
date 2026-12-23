using Microsoft.AspNetCore.Mvc;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// The announcements showing now: public ones to anyone, and to someone signed in also the ones for users, less those
/// they dismissed. Also served as Mastodon's client API, which is for signed-in users only.
/// </summary>
[ApiController]
public sealed class AnnouncementsController(IAuthService authService, Announcements announcements) : ControllerBase
{
    [HttpGet("/api/announcements")]
    [AppScope(AppScopes.Read)]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => Ok(await announcements.ActiveAsync(await ViewerIdAsync(cancellationToken), cancellationToken: cancellationToken));

    [HttpPost("/api/announcements/{id:guid}/dismiss")]
    [AppScope(AppScopes.WriteProfile)]
    public async Task<IActionResult> Dismiss(Guid id, CancellationToken cancellationToken)
        => await ViewerIdAsync(cancellationToken) is not { } viewer ? Unauthorized()
            : await announcements.DismissAsync(id, viewer, cancellationToken) ? NoContent() : NotFound();

    /// <summary>Mastodon lists dismissed ones too, marked <c>read</c>.</summary>
    [HttpGet("/api/v1/announcements")]
    [AppScope(AppScopes.Read)]
    public async Task<IActionResult> MastodonList(CancellationToken cancellationToken)
    {
        if (await ViewerIdAsync(cancellationToken) is not { } viewer)
        {
            return MastodonUnauthorized();
        }

        var showing = await announcements.ActiveAsync(viewer, withDismissed: true, cancellationToken: cancellationToken);
        return Ok(showing.Select(Announcements.ToMastodon));
    }

    /// <summary>Mastodon wants <c>write:accounts</c>, which Studiofed doesn't have; <c>write:profile</c> is the nearest.</summary>
    [HttpPost("/api/v1/announcements/{id}/dismiss")]
    [AppScope(AppScopes.WriteProfile)]
    public async Task<IActionResult> MastodonDismiss(string id, CancellationToken cancellationToken)
    {
        if (await ViewerIdAsync(cancellationToken) is not { } viewer)
        {
            return MastodonUnauthorized();
        }

        return Guid.TryParse(id, out var guid) && await announcements.DismissAsync(guid, viewer, cancellationToken)
            ? Ok(new { })
            : NotFound(new { error = "Record not found" });
    }

    private IActionResult MastodonUnauthorized() => Unauthorized(new { error = "The access token is invalid" });

    private async Task<Guid?> ViewerIdAsync(CancellationToken cancellationToken)
        => (await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken))?.Id;
}

/// <summary>Writing announcements (ops token or an admin's bearer token).</summary>
[ApiController]
[Route("api/ops/announcements")]
public sealed class OpsAnnouncementsController(IOpsAuthService opsAuth, Announcements announcements) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => await opsAuth.IsAuthorizedAsync(Request, cancellationToken) ? Ok(await announcements.ListAllAsync(cancellationToken)) : Unauthorized();

    [HttpPost]
    public async Task<IActionResult> Add([FromBody] AnnouncementEdit body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var (announcement, error) = await announcements.AddAsync(body, cancellationToken);
        return error is null ? Ok(announcement) : BadRequest(new { message = error });
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] AnnouncementEdit body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var (announcement, error) = await announcements.UpdateAsync(id, body, cancellationToken);
        return error is not null ? BadRequest(new { message = error }) : announcement is null ? NotFound() : Ok(announcement);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        => !await opsAuth.IsAuthorizedAsync(Request, cancellationToken) ? Unauthorized()
            : await announcements.DeleteAsync(id, cancellationToken) ? NoContent() : NotFound();
}
