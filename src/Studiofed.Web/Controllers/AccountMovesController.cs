using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>Aliases and moving to another account, as Mastodon's Settings → Account → Moving.</summary>
[ApiController]
public sealed class AccountMovesController(AccountMoves moves, IAuthService authService) : ControllerBase
{
    /// <summary>The account's aliases, where it moved (or null), and when it can next move (null when it can now).</summary>
    [HttpGet("/api/profile/migration")]
    public Task<IActionResult> State(CancellationToken cancellationToken)
        => SignedInAsync(async user =>
            await moves.StateAsync(Request, user.Id, cancellationToken) is { } state ? Ok(state) : NotFound(), cancellationToken);

    /// <summary>Lists another account (<c>@name@server</c> or its address) as this person's: the step before moving here from it.</summary>
    [HttpPost("/api/profile/aliases")]
    public Task<IActionResult> AddAlias([FromBody] AliasRequest body, CancellationToken cancellationToken)
        => SignedInAsync(async user => Result(await moves.AddAliasAsync(Request, user.Id, body.Handle, cancellationToken)), cancellationToken);

    [HttpDelete("/api/profile/aliases")]
    public Task<IActionResult> RemoveAlias([FromQuery] string uri, CancellationToken cancellationToken)
        => SignedInAsync(async user =>
        {
            await moves.RemoveAliasAsync(Request, user.Id, uri, cancellationToken);
            return NoContent();
        }, cancellationToken);

    /// <summary>Moves this account to another, confirmed with the password. The other account must list this one as an alias.</summary>
    [HttpPost("/api/profile/move")]
    [EnableRateLimiting(ApiAuthController.SignInRateLimitPolicy)]
    public Task<IActionResult> Move([FromBody] MoveRequest body, CancellationToken cancellationToken)
        => SignedInAsync(async user => Result(await moves.MoveAsync(Request, user.Id, body.Handle, body.Password, cancellationToken)), cancellationToken);

    /// <summary>Cancels the redirect, making the account usable again.</summary>
    [HttpDelete("/api/profile/move")]
    public Task<IActionResult> CancelMove(CancellationToken cancellationToken)
        => SignedInAsync(async user =>
        {
            await moves.CancelMoveAsync(Request, user.Id, cancellationToken);
            return NoContent();
        }, cancellationToken);

    private IActionResult Result(string? error) => error is null ? NoContent() : this.Refused(error);

    private async Task<IActionResult> SignedInAsync(Func<AuthUser, Task<IActionResult>> action, CancellationToken cancellationToken)
    {
        var user = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        return user is null ? Unauthorized() : await action(user);
    }
}

public sealed record AliasRequest(string? Handle);
public sealed record MoveRequest(string? Handle, string? Password);
