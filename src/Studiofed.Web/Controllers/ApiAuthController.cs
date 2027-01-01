using Studiofed.Web.Models;
using Studiofed.Web.Middleware;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class ApiAuthController(IAuthService authService, Registrations registrations, IOptions<AuthOptions> authOptions, TwoFactor twoFactor) : ControllerBase
{
    /// <summary>
    /// Caps sign-in attempts per client address (Auth:SignInAttemptsPerMinute). Signing up, confirming, and asking for
    /// or using a password reset share it, so none of them can be scripted to guess tokens or send floods of email.
    /// </summary>
    public const string SignInRateLimitPolicy = "sign-in";

    /// <summary>How registration works here: the sign-up page reads it first.</summary>
    [HttpGet("registration")]
    public IActionResult Registration() => Ok(registrations.Info());

    /// <summary>Who an invite link is from, so the sign-up page can say so; 404 when it can't be used.</summary>
    [HttpGet("invites/{code}")]
    public async Task<IActionResult> Invite(string code, CancellationToken cancellationToken)
        => await registrations.CheckInviteAsync(code, cancellationToken) is { } invite ? Ok(invite) : NotFound(ApiErrors.NotFound("This invite link is invalid or has expired."));

    /// <summary>
    /// Signs up. <c>status</c> says what happens next: <c>signed-in</c> (with <c>token</c> and <c>user</c>),
    /// <c>confirm-email</c> or <c>pending-approval</c>.
    /// </summary>
    [HttpPost("register")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> Register([FromBody] RegisterRequest requestBody, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestBody.Username)
            || string.IsNullOrWhiteSpace(requestBody.Email)
            || string.IsNullOrWhiteSpace(requestBody.Password))
        {
            return ValidationProblem("username, email and password are required.");
        }

        var result = await registrations.RegisterAsync(
            Request,
            new NewSignUp(requestBody.Username, requestBody.Email, requestBody.Password, requestBody.InviteCode, requestBody.Reason, requestBody.Agreement),
            cancellationToken);
        return Outcome(result);
    }

    /// <summary>Confirms an email address from the link in the confirmation email.</summary>
    [HttpPost("confirm-email")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> ConfirmEmail([FromBody] TokenRequest requestBody, CancellationToken cancellationToken)
        => Outcome(await registrations.ConfirmEmailAsync(Request, requestBody.Token, cancellationToken));

    /// <summary>Sends a new confirmation link. Always 202, so it doesn't reveal which addresses have signed up.</summary>
    [HttpPost("resend-confirmation")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> ResendConfirmation([FromBody] ResendConfirmationRequest requestBody, CancellationToken cancellationToken)
    {
        await registrations.ResendConfirmationAsync(Request, requestBody.Email, cancellationToken);
        return Accepted(new { message = "If that address is waiting to be confirmed, a new link is on its way." });
    }

    /// <summary>An applicant's view of their application, from the link in an admin's question.</summary>
    [HttpGet("application")]
    public async Task<IActionResult> Application([FromQuery] string? token, CancellationToken cancellationToken)
        => await registrations.ThreadAsync(token, cancellationToken) is { } thread ? Ok(thread) : NotFound(ApiErrors.NotFound("This link is invalid, or the application has been decided."));

    /// <summary>The applicant's answer to an admin's question.</summary>
    [HttpPost("application/reply")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> ReplyToApplication([FromBody] ApplicationReplyRequest requestBody, CancellationToken cancellationToken)
        => await registrations.ReplyAsync(Request, requestBody.Token, requestBody.Text, cancellationToken) is { } error
            ? BadRequest(new { error })
            : NoContent();

    private IActionResult Outcome(RegisterResult result)
    {
        if (!result.Success)
        {
            return BadRequest(new { error = result.Error });
        }

        return result.Outcome switch
        {
            RegisterOutcome.ConfirmEmail => Accepted(new { status = "confirm-email" }),
            RegisterOutcome.PendingApproval => Accepted(new { status = "pending-approval" }),
            _ => Ok(new { status = "signed-in", token = result.AccessToken, user = result.User })
        };
    }

    /// <summary>
    /// Signs in with a password. For an account with two-factor sign-in this answers 403 with code
    /// <c>two_factor_required</c>, a <c>challenge</c>, the <c>methods</c> it can be answered with (totp, passkey,
    /// recovery_code) and, when a passkey can, <c>passkeyOptions</c> for navigator.credentials.get; finish at
    /// login/second-factor.
    /// </summary>
    [HttpPost("login")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> Login([FromBody] LoginRequest requestBody, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestBody.UsernameOrEmail) || string.IsNullOrWhiteSpace(requestBody.Password))
        {
            return ValidationProblem("usernameOrEmail and password are required.");
        }

        var result = await authService.LoginAsync(requestBody.UsernameOrEmail, requestBody.Password, cancellationToken);
        if (result.Code == SignUpCodes.TwoFactorRequired)
        {
            var prompt = await twoFactor.BeginSecondFactorAsync(Request, result.User!.Id, result.PasswordDigest, cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = result.Error, code = result.Code, prompt.Challenge, prompt.Methods, prompt.PasskeyOptions });
        }

        if (!result.Success)
        {
            return result.Code is null
                ? Unauthorized(new { error = result.Error })
                : StatusCode(StatusCodes.Status403Forbidden, new { error = result.Error, code = result.Code });
        }

        return Ok(new { token = result.AccessToken, user = result.User });
    }

    /// <summary>
    /// Finishes a password sign-in with the second factor: <c>code</c> (from the authenticator app, or a recovery code)
    /// or <c>credential</c> (the passkey's answer to passkeyOptions, as PublicKeyCredential.toJSON() gives it).
    /// </summary>
    [HttpPost("login/second-factor")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> SecondFactor([FromBody] SecondFactorRequest requestBody, CancellationToken cancellationToken)
        => Session(await twoFactor.FinishSecondFactorAsync(Request, requestBody.Challenge, requestBody.Code, requestBody.Credential, cancellationToken));

    /// <summary>Starts signing in with a passkey alone: a <c>challenge</c> and <c>options</c> for navigator.credentials.get.</summary>
    [HttpPost("passkey/options")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> PasskeyOptions(CancellationToken cancellationToken)
    {
        var start = await twoFactor.BeginPasskeySignInAsync(Request, cancellationToken);
        return Ok(new { start.Challenge, options = start.PasskeyOptions });
    }

    /// <summary>Signs in with the passkey's answer to passkey/options.</summary>
    [HttpPost("passkey")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> PasskeySignIn([FromBody] PasskeySignInRequest requestBody, CancellationToken cancellationToken)
        => requestBody.Credential is { } credential
            ? Session(await twoFactor.FinishPasskeySignInAsync(Request, requestBody.Challenge, credential, cancellationToken))
            : ValidationProblem("credential is required.");

    private IActionResult Session(AuthResult result)
        => result.Success ? Ok(new { token = result.AccessToken, user = result.User }) : Unauthorized(new { error = result.Error });

    /// <summary>Ends the current session. Always 204.</summary>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        await authService.LogoutAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Ends the session whose token has this SHA-256 (in hex). A browser that signed out while the server couldn't be
    /// reached keeps only that, which can end the session later but not use it. Always 204.
    /// </summary>
    [HttpPost("end-session")]
    public async Task<IActionResult> EndSession([FromBody] EndSessionRequest requestBody, CancellationToken cancellationToken)
    {
        await authService.EndSessionAsync(requestBody.Session, cancellationToken);
        return NoContent();
    }

    /// <summary>Changes the signed-in user's password and signs out their other sessions.</summary>
    [HttpPost("change-password")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest requestBody, CancellationToken cancellationToken)
    {
        if (await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken) is not { } user)
        {
            return Unauthorized();
        }

        var header = Request.Headers.Authorization.ToString();
        return await authService.ChangePasswordAsync(user.Id, requestBody.CurrentPassword ?? string.Empty, requestBody.NewPassword ?? string.Empty, header, cancellationToken) is { } error
            ? this.Refused(error)
            : NoContent();
    }

    [HttpGet("me")]
    [AppScope(AppScopes.Profile)]
    public async Task<IActionResult> Me(CancellationToken cancellationToken)
    {
        var user = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        return Ok(user);
    }

    [HttpPost("forgot-password")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest requestBody, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestBody.UsernameOrEmail))
        {
            return ValidationProblem("usernameOrEmail is required.");
        }

        var token = await authService.RequestPasswordResetAsync(requestBody.UsernameOrEmail, cancellationToken);
        if (authOptions.Value.ExposePasswordResetTokenInResponse)
        {
            return Accepted(new { message = "If an account exists, a reset token has been issued.", resetToken = token });
        }

        return Accepted(new { message = "If an account exists, password reset instructions were sent." });
    }

    [HttpPost("reset-password")]
    [EnableRateLimiting(SignInRateLimitPolicy)]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest requestBody, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestBody.Token) || string.IsNullOrWhiteSpace(requestBody.NewPassword))
        {
            return ValidationProblem("token and newPassword are required.");
        }

        var ok = await authService.ResetPasswordAsync(requestBody.Token, requestBody.NewPassword, cancellationToken);
        if (!ok)
        {
            return BadRequest(new { error = "Invalid or expired reset token." });
        }

        return Ok(new { message = "Password reset successful." });
    }
}

/// <summary><c>Agreement</c>: the person ticked "I agree to the server rules and policies"; sign-up needs it, as on Mastodon.</summary>
public sealed record RegisterRequest(string Username, string Email, string Password, string? InviteCode, string? Reason = null, bool Agreement = false);
public sealed record TokenRequest(string? Token);
public sealed record EndSessionRequest(string? Session);
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public sealed record ResendConfirmationRequest(string? Email);
public sealed record ApplicationReplyRequest(string? Token, string? Text);
public sealed record LoginRequest(string UsernameOrEmail, string Password);
public sealed record SecondFactorRequest(string? Challenge, string? Code, JsonElement? Credential);
public sealed record PasskeySignInRequest(string? Challenge, JsonElement? Credential);
public sealed record ForgotPasswordRequest(string UsernameOrEmail);
public sealed record ResetPasswordRequest(string Token, string NewPassword);

