using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// The signed-in account's two-factor sign-in: an authenticator app, passkeys and recovery codes. Sessions only:
/// apps can't reach it. Turning a factor off, or making new recovery codes, needs the password again.
/// </summary>
[ApiController]
[Route("api/auth/two-factor")]
public sealed class ApiTwoFactorController(IAuthService authService, TwoFactor twoFactor) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
        => await ViewerAsync(cancellationToken) is { } viewer ? Ok(Status(await twoFactor.StatusAsync(viewer.Id, cancellationToken))) : Unauthorized();

    /// <summary>Starts setting up an authenticator app: its <c>secret</c> and an otpauth:// <c>uri</c> for a QR code.</summary>
    [HttpPost("totp")]
    public async Task<IActionResult> BeginTotp(CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        return await twoFactor.BeginTotpAsync(Request, viewer.Id, cancellationToken) is { } setup
            ? Ok(new { setup.Secret, setup.Uri })
            : Conflict(new { error = "An authenticator app is already set up. Turn it off first." });
    }

    /// <summary>Turns the app on with a code from it. Answers <c>recoveryCodes</c>, shown this once (empty if the account already has some).</summary>
    [HttpPost("totp/confirm")]
    public async Task<IActionResult> ConfirmTotp([FromBody] TotpCodeRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        return await twoFactor.ConfirmTotpAsync(viewer.Id, body.Code, cancellationToken) is { } codes
            ? Ok(new { recoveryCodes = codes })
            : BadRequest(new { error = "That code didn't match. Check the time on your device and try again." });
    }

    [HttpPost("totp/disable")]
    public async Task<IActionResult> DisableTotp([FromBody] PasswordRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        return await twoFactor.DisableTotpAsync(viewer.Id, body.Password, cancellationToken) is { } error ? BadRequest(new { error }) : NoContent();
    }

    /// <summary>Replaces the recovery codes; the old ones stop working.</summary>
    [HttpPost("recovery-codes")]
    public async Task<IActionResult> NewRecoveryCodes([FromBody] PasswordRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        return await twoFactor.NewRecoveryCodesAsync(viewer.Id, body.Password, cancellationToken) is { } codes
            ? Ok(new { recoveryCodes = codes })
            : BadRequest(new { error = "The password is wrong, or two-factor sign-in is off." });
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

    /// <summary>Keeps the passkey the browser made (<c>credential</c>, as PublicKeyCredential.toJSON() gives it) under <c>name</c>.</summary>
    [HttpPost("passkeys")]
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

        var (passkey, codes, error) = await twoFactor.FinishPasskeyRegistrationAsync(Request, viewer.Id, body.Challenge, body.Name, credential, cancellationToken);
        return passkey is null
            ? BadRequest(new { error })
            : Ok(new { passkey = new { passkey.Id, passkey.Name, passkey.CreatedUtc, passkey.LastUsedUtc }, recoveryCodes = codes });
    }

    [HttpPost("passkeys/{id:guid}/delete")]
    public async Task<IActionResult> RemovePasskey(Guid id, [FromBody] PasswordRequest body, CancellationToken cancellationToken)
    {
        if (await ViewerAsync(cancellationToken) is not { } viewer)
        {
            return Unauthorized();
        }

        return await twoFactor.RemovePasskeyAsync(viewer.Id, id, body.Password, cancellationToken) is { } error ? BadRequest(new { error }) : NoContent();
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
public sealed record PasswordRequest(string? Password);
public sealed record AddPasskeyRequest(string? Challenge, string? Name, JsonElement? Credential);
