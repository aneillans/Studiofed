using Microsoft.AspNetCore.Mvc;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>Deleting your own account, and admins suspending, unsuspending and deleting accounts.</summary>
[ApiController]
public sealed class AccountsController(Accounts accounts, IAuthService authService, IOpsAuthService opsAuth) : ControllerBase
{
    /// <summary>Deletes the signed-in account. The body repeats the username and gives the password, as Mastodon asks.</summary>
    [HttpPost("/api/profile/delete")]
    public async Task<IActionResult> DeleteOwn([FromBody] DeleteAccountRequest body, CancellationToken cancellationToken)
    {
        var user = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        var error = await accounts.DeleteOwnAsync(Request, user.Id, body.Username, body.Password, cancellationToken);
        return error is null ? NoContent() : BadRequest(new { error });
    }

    [HttpPost("/api/ops/users/{id:guid}/suspend")]
    public Task<IActionResult> Suspend(Guid id, CancellationToken cancellationToken)
        => AsAdminAsync(acting => accounts.SuspendAsync(Request, id, acting, cancellationToken), cancellationToken);

    [HttpPost("/api/ops/users/{id:guid}/unsuspend")]
    public Task<IActionResult> Unsuspend(Guid id, CancellationToken cancellationToken)
        => AsAdminAsync(_ => accounts.UnsuspendAsync(Request, id, cancellationToken), cancellationToken);

    [HttpDelete("/api/ops/users/{id:guid}")]
    public Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        => AsAdminAsync(acting => accounts.DeleteAsync(Request, id, acting, cancellationToken), cancellationToken);

    private async Task<IActionResult> AsAdminAsync(Func<Guid?, Task<string?>> action, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        // Null with the ops token, which isn't anyone's account.
        var acting = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        var error = await action(acting?.Id);
        return error switch
        {
            null => NoContent(),
            "Account not found." => NotFound(new { error }),
            _ => BadRequest(new { error })
        };
    }
}

public sealed record DeleteAccountRequest(string? Username, string? Password);
