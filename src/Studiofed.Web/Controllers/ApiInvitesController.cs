using Microsoft.AspNetCore.Mvc;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>The signed-in user's invite links.</summary>
[ApiController]
[Route("api/invites")]
public sealed class ApiInvitesController(IAuthService authService, Invites invites) : ControllerBase
{
    /// <summary>Whether the user may invite, and their invites, newest first.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        if (await CurrentAsync(cancellationToken) is not { } user)
        {
            return Unauthorized();
        }

        return Ok(new { canInvite = invites.MayInvite(user), invites = await invites.ListAsync(Request, user.Id, cancellationToken) });
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateInviteRequest body, CancellationToken cancellationToken)
    {
        if (await CurrentAsync(cancellationToken) is not { } user)
        {
            return Unauthorized();
        }

        var (invite, error) = await invites.CreateAsync(Request, user, new NewInvite(body.MaxUses, body.ExpiresInMinutes, body.AutoFollow, body.Comment), cancellationToken);
        if (invite is null)
        {
            return invites.MayInvite(user) ? BadRequest(new { error }) : StatusCode(StatusCodes.Status403Forbidden, new { error });
        }

        return Ok(invite);
    }

    /// <summary>Stops an invite working. It stays listed, as expired.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Expire(Guid id, CancellationToken cancellationToken)
    {
        if (await CurrentAsync(cancellationToken) is not { } user)
        {
            return Unauthorized();
        }

        return await invites.ExpireAsync(user.Id, id, cancellationToken) ? NoContent() : NotFound();
    }

    private Task<AuthUser?> CurrentAsync(CancellationToken cancellationToken)
        => authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
}

public sealed record CreateInviteRequest(int? MaxUses, int? ExpiresInMinutes, bool AutoFollow = false, string? Comment = null);
