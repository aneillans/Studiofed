using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Deleting your own account; moderators and admins listing, suspending and unsuspending accounts; admins deleting accounts,
/// changing their role and resetting their two-factor sign-in.
/// </summary>
[ApiController]
public sealed class AccountsController(Accounts accounts, IAuthService authService, IOpsAuthService opsAuth) : ControllerBase
{
    /// <summary>Deletes the signed-in account. The body repeats the username and gives the password, as Mastodon asks.</summary>
    [HttpPost("/api/profile/delete")]
    [EnableRateLimiting(ApiAuthController.SignInRateLimitPolicy)]
    public async Task<IActionResult> DeleteOwn([FromBody] DeleteAccountRequest body, CancellationToken cancellationToken)
    {
        var user = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        var error = await accounts.DeleteOwnAsync(Request, user.Id, body.Username, body.Password, cancellationToken);
        return error is null ? NoContent() : this.Refused(error);
    }

    /// <summary>
    /// Accounts A to Z, a page at a time: pass <c>next</c> as <c>cursor</c> for the page after. Deleted ones are left out
    /// unless <c>state</c> asks for them. <c>search</c> looks in usernames and display names, and for admins in email
    /// addresses, which moderators aren't shown.
    /// </summary>
    [HttpGet("/api/ops/users")]
    public async Task<IActionResult> List([FromQuery] string? search = null, [FromQuery] string? state = null, [FromQuery] string? role = null, [FromQuery] string? cursor = null, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        if (!await opsAuth.IsStaffAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (state?.ToLowerInvariant() is not (null or "" or "active" or "suspended" or "deleted"))
        {
            return BadRequest(new { error = "state must be active, suspended or deleted." });
        }

        UserRole? withRole = null;
        if (!string.IsNullOrEmpty(role))
        {
            if (!Enum.TryParse<UserRole>(role, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            {
                return BadRequest(new { error = "role must be User, Moderator or Admin." });
            }

            withRole = parsed;
        }

        var byEmail = await opsAuth.IsAuthorizedAsync(Request, cancellationToken);
        var (users, next) = await accounts.ListAsync(search, byEmail, state?.ToLowerInvariant(), withRole, cursor, Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(new
        {
            items = users.Select(x => new
            {
                x.Id,
                x.Username,
                x.DisplayName,
                x.AutoApproveFollows,
                IsAdmin = x.Role == UserRole.Admin,
                x.Role,
                x.CreatedUtc,
                x.SuspendedUtc,
                x.DeletedUtc,
                State = x.DeletedUtc is not null ? "deleted" : x.SuspendedUtc is not null ? "suspended" : "active"
            }),
            next
        });
    }

    [HttpPost("/api/ops/users/{id:guid}/suspend")]
    public Task<IActionResult> Suspend(Guid id, CancellationToken cancellationToken)
        => AsStaffAsync(acting => accounts.SuspendAsync(Request, id, acting, cancellationToken), cancellationToken);

    [HttpPost("/api/ops/users/{id:guid}/unsuspend")]
    public Task<IActionResult> Unsuspend(Guid id, CancellationToken cancellationToken)
        => AsStaffAsync(acting => accounts.UnsuspendAsync(Request, id, acting, cancellationToken), cancellationToken);

    /// <summary>Gives the account a role: <c>User</c>, <c>Moderator</c> or <c>Admin</c>.</summary>
    [HttpPost("/api/ops/users/{id:guid}/role")]
    public Task<IActionResult> SetRole(Guid id, [FromBody] SetRoleRequest body, CancellationToken cancellationToken)
        => AsAdminAsync(acting => accounts.SetRoleAsync(id, body.Role, acting, cancellationToken), cancellationToken);

    [HttpDelete("/api/ops/users/{id:guid}")]
    public Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        => AsAdminAsync(acting => accounts.DeleteAsync(Request, id, acting, cancellationToken), cancellationToken);

    /// <summary>
    /// Turns two-factor sign-in off for an account that lost its authenticator app, passkeys and recovery codes. Its
    /// password signs in alone again (an admin's then only reaches the two-factor setup).
    /// </summary>
    [HttpPost("/api/ops/users/{id:guid}/two-factor/reset")]
    public Task<IActionResult> ResetTwoFactor(Guid id, [FromServices] TwoFactor twoFactor, CancellationToken cancellationToken)
        => AsAdminAsync(async _ => await twoFactor.ResetAsync(id, cancellationToken) ? null : "Account not found.", cancellationToken);

    private async Task<IActionResult> AsAdminAsync(Func<Guid?, Task<string?>> action, CancellationToken cancellationToken)
        => await opsAuth.IsAuthorizedAsync(Request, cancellationToken) ? await RunAsync(action, cancellationToken) : Unauthorized();

    private async Task<IActionResult> AsStaffAsync(Func<Guid?, Task<string?>> action, CancellationToken cancellationToken)
        => await opsAuth.IsStaffAsync(Request, cancellationToken) ? await RunAsync(action, cancellationToken) : Unauthorized();

    private async Task<IActionResult> RunAsync(Func<Guid?, Task<string?>> action, CancellationToken cancellationToken)
    {
        // Null with the ops token, which isn't anyone's account.
        var acting = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        var error = await action(acting?.Id);
        return error switch
        {
            null => NoContent(),
            "Account not found." => NotFound(ApiErrors.NotFound(error)),
            _ => BadRequest(new { error })
        };
    }
}

public sealed record DeleteAccountRequest(string? Username, string? Password);
public sealed record SetRoleRequest(UserRole Role);
