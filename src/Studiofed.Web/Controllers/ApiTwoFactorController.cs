using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// The signed-in account's two-factor sign-in: an authenticator app, passkeys and recovery codes. Sessions only:
/// apps can't reach it. Turning a factor off, making new recovery codes and adding a passkey need the password again
/// and, with two-factor on, <c>stepUp</c>: the <c>challenge</c> from step-up, answered with a <c>code</c> (app or
/// recovery) or a passkey's <c>credential</c>.
/// </summary>
[ApiController]
[Route("api/auth/two-factor")]
public sealed class ApiTwoFactorController(IAuthService authService, TwoFactor twoFactor) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
        => await ViewerAsync(cancellationToken) is { } viewer ? Ok(Status(await twoFactor.StatusAsync(viewer.Id, cancellationToken))) : Unauthorized();

    /// <summary>
    /// Starts setting up an authenticator app: its <c>secret</c> and an otpauth:// <c>uri</c> for a QR code. Takes the
    /// password, as it leads to a new way of signing in.
    /// </summary>
    [HttpPost("totp")]
    [EnableRateLimiting(ApiAuthController.SignInRateLimitPolicy)]
    public async Task<IActionResult> BeginTotp([FromBody] ConfirmRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        var (secret, uri, error) = await twoFactor.BeginTotpAsync(Request, viewer.Id, body.Password, body.StepUp, cancellationToken);
        return error switch
        {
            null => Ok(new { secret, uri }),
            TwoFactor.AlreadySetUp => Conflict(new { error }),
            _ => this.Refused(error)
        };
    }

    /// <summary>
    /// Starts proving a second factor before a change: a <c>challenge</c>, the <c>methods</c> that can answer it and,
    /// when a passkey can, <c>passkeyOptions</c> for navigator.credentials.get. With two-factor off, methods is empty.
    /// </summary>
    [HttpPost("step-up")]
    public async Task<IActionResult> StepUp(CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        var start = await twoFactor.BeginStepUpAsync(Request, viewer.Id, cancellationToken);
        return Ok(new { start.Challenge, start.Methods, start.PasskeyOptions });
    }

    /// <summary>
    /// Turns the app on with a code from it. Answers <c>recoveryCodes</c>, shown this once (empty if the account already
    /// has some). Turning two-factor on signs out the account's other sessions.
    /// </summary>
    [HttpPost("totp/confirm")]
    [EnableRateLimiting(ApiAuthController.SignInRateLimitPolicy)]
    public async Task<IActionResult> ConfirmTotp([FromBody] TotpCodeRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        return await twoFactor.ConfirmTotpAsync(viewer.Id, body.Code, Request.Headers.Authorization.ToString(), cancellationToken) is { } codes
            ? Ok(new { recoveryCodes = codes })
            : BadRequest(new { error = "That code didn't match. Check the time on your device and try again, or start setting it up again." });
    }

    [HttpPost("totp/disable")]
    [EnableRateLimiting(ApiAuthController.SignInRateLimitPolicy)]
    public async Task<IActionResult> DisableTotp([FromBody] ConfirmRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        return await twoFactor.DisableTotpAsync(Request, viewer.Id, body.Password, body.StepUp, cancellationToken) is { } error ? this.Refused(error) : NoContent();
    }

    /// <summary>Replaces the recovery codes; the old ones stop working.</summary>
    [HttpPost("recovery-codes")]
    [EnableRateLimiting(ApiAuthController.SignInRateLimitPolicy)]
    public async Task<IActionResult> NewRecoveryCodes([FromBody] ConfirmRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        var (codes, error) = await twoFactor.NewRecoveryCodesAsync(Request, viewer.Id, body.Password, body.StepUp, cancellationToken);
        return codes is not null ? Ok(new { recoveryCodes = codes }) : this.Refused(error);
    }

    /// <summary>Starts registering a passkey: a <c>challenge</c> and <c>options</c> for navigator.credentials.create.</summary>
    [HttpPost("passkeys/options")]
    public async Task<IActionResult> PasskeyOptions(CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        var start = await twoFactor.BeginPasskeyRegistrationAsync(Request, viewer.Id, cancellationToken);
        return Ok(new { start.Challenge, options = start.PasskeyOptions });
    }

    /// <summary>
    /// Keeps the passkey the browser made (<c>credential</c>, as PublicKeyCredential.toJSON() gives it) under <c>name</c>.
    /// A passkey signs in by itself, so this needs <c>password</c>, and <c>stepUp</c> when two-factor is already on.
    /// </summary>
    [HttpPost("passkeys")]
    [EnableRateLimiting(ApiAuthController.SignInRateLimitPolicy)]
    public async Task<IActionResult> AddPasskey([FromBody] AddPasskeyRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        if (body.Credential is not { } credential)
        {
            return ValidationProblem("credential is required.");
        }

        var (passkey, codes, error) = await twoFactor.FinishPasskeyRegistrationAsync(
            Request, viewer.Id, body.Challenge, body.Name, credential, body.Password, body.StepUp, Request.Headers.Authorization.ToString(), cancellationToken);
        return passkey is null
            ? this.Refused(error)
            : Ok(new { passkey = new { passkey.Id, passkey.Name, passkey.CreatedUtc, passkey.LastUsedUtc }, recoveryCodes = codes });
    }

    [HttpPost("passkeys/{id:guid}/delete")]
    [EnableRateLimiting(ApiAuthController.SignInRateLimitPolicy)]
    public async Task<IActionResult> RemovePasskey(Guid id, [FromBody] ConfirmRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        return await twoFactor.RemovePasskeyAsync(Request, viewer.Id, id, body.Password, body.StepUp, cancellationToken) is { } error ? this.Refused(error) : NoContent();
    }

    private Task<AuthUser?> ViewerAsync(CancellationToken cancellationToken)
        => authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);

    private static object Status(TwoFactorStatus status) => new
    {
        status.Enabled,
        status.TotpEnabled,
        status.RecoveryCodesLeft,
        status.Required,
        passkeys = status.Passkeys.Select(x => new { x.Id, x.Name, x.CreatedUtc, x.LastUsedUtc })
    };
}

public sealed record TotpCodeRequest(string? Code);
/// <summary>The password, and <c>stepUp</c> (see step-up) when two-factor is on.</summary>
public sealed record ConfirmRequest(string? Password, StepUp? StepUp = null);
public sealed record AddPasskeyRequest(string? Challenge, string? Name, JsonElement? Credential, string? Password = null, StepUp? StepUp = null);
