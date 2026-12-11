using Microsoft.AspNetCore.Mvc;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>The admin review queue for sign-ups (ops token or an admin's bearer token).</summary>
[ApiController]
[Route("api/ops/sign-ups")]
public sealed class OpsSignUpsController(IOpsAuthService opsAuth, IAuthService authService, Registrations registrations) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => await opsAuth.IsAuthorizedAsync(Request, cancellationToken)
            ? Ok(await registrations.ListAsync(cancellationToken))
            : Unauthorized();

    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid id, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        return await registrations.ApproveAsync(Request, id, cancellationToken) is { } error ? BadRequest(new { message = error }) : NoContent();
    }

    /// <summary>Rejects and deletes the application; with <c>notify</c>, emails the applicant (with <c>message</c>, if given).</summary>
    [HttpPost("{id:guid}/reject")]
    public async Task<IActionResult> Reject(Guid id, [FromBody] RejectSignUpRequest? body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        return await registrations.RejectAsync(id, body?.Message, body?.Notify ?? false, cancellationToken) ? NoContent() : NotFound();
    }

    /// <summary>Emails the applicant a question; their answer comes back to this queue.</summary>
    [HttpPost("{id:guid}/request-info")]
    public async Task<IActionResult> RequestInfo(Guid id, [FromBody] SignUpQuestionRequest body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var admin = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        return await registrations.RequestInfoAsync(Request, id, admin?.Username, body.Message, cancellationToken) is { } error
            ? BadRequest(new { message = error })
            : NoContent();
    }
}

public sealed record RejectSignUpRequest(string? Message, bool Notify = false);
public sealed record SignUpQuestionRequest(string? Message);
