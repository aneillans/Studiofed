using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// The signed-in account's email address. Sessions only: apps can't reach it. Changing it needs the password and, with
/// two-factor on, <c>stepUp</c> as at /api/auth/two-factor.
/// </summary>
[ApiController]
[Route("api/auth/email")]
public sealed class ApiEmailController(IAuthService authService, EmailChanges changes) : ControllerBase
{
    /// <summary>The address (<c>email</c>) and, while a change waits to be confirmed, the new one (<c>pendingEmail</c>).</summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        var (email, pendingEmail) = await changes.StatusAsync(viewer.Id, cancellationToken);
        return Ok(new { email, pendingEmail });
    }

    /// <summary>
    /// Changes the address. <c>status</c> says what happens next: <c>confirm-email</c> (once the link sent to the new
    /// address is opened) or <c>changed</c> (on a server that doesn't send email).
    /// </summary>
    [HttpPost]
    [EnableRateLimiting(ApiAuthController.SignInRateLimitPolicy)]
    public async Task<IActionResult> Change([FromBody] ChangeEmailRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        var result = await changes.RequestAsync(Request, viewer.Id, body.Email, body.Password, body.StepUp, cancellationToken);
        return result.Error is { } error ? BadRequest(new { error })
            : result.Outcome == EmailChangeOutcome.Changed ? Ok(new { status = "changed" })
            : Accepted(new { status = "confirm-email" });
    }

    /// <summary>Cancels a change that hasn't been confirmed.</summary>
    [HttpDelete]
    public async Task<IActionResult> Cancel(CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        await changes.CancelAsync(viewer.Id, cancellationToken);
        return NoContent();
    }

    /// <summary>Confirms the new address from the link sent there. Works signed out.</summary>
    [HttpPost("confirm")]
    [EnableRateLimiting(ApiAuthController.SignInRateLimitPolicy)]
    public async Task<IActionResult> Confirm([FromBody] TokenRequest body, CancellationToken cancellationToken)
        => await changes.ConfirmAsync(body.Token, cancellationToken) is { } error ? BadRequest(new { error }) : NoContent();

    private Task<AuthUser?> ViewerAsync(CancellationToken cancellationToken)
        => authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
}

public sealed record ChangeEmailRequest(string? Email, string? Password, StepUp? StepUp = null);
