using Studiofed.Web.Models;
using Studiofed.Web.Middleware;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class ApiAuthController(IAuthService authService, Registrations registrations, IOptions<AuthOptions> authOptions) : ControllerBase
{
    /// <summary>How registration works here: the sign-up page reads it first.</summary>
    [HttpGet("registration")]
    public IActionResult Registration() => Ok(registrations.Info());

    /// <summary>Who an invite link is from, so the sign-up page can say so; 404 when it can't be used.</summary>
    [HttpGet("invites/{code}")]
    public async Task<IActionResult> Invite(string code, CancellationToken cancellationToken)
        => await registrations.CheckInviteAsync(code, cancellationToken) is { } invite ? Ok(invite) : NotFound(new { error = "This invite link is invalid or has expired." });

    /// <summary>
    /// Signs up. <c>status</c> says what happens next: <c>signed-in</c> (with <c>token</c> and <c>user</c>),
    /// <c>confirm-email</c> or <c>pending-approval</c>.
    /// </summary>
    [HttpPost("register")]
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
    public async Task<IActionResult> ConfirmEmail([FromBody] TokenRequest requestBody, CancellationToken cancellationToken)
        => Outcome(await registrations.ConfirmEmailAsync(Request, requestBody.Token, cancellationToken));

    /// <summary>Sends a new confirmation link. Always 202, so it doesn't reveal which addresses have signed up.</summary>
    [HttpPost("resend-confirmation")]
    public async Task<IActionResult> ResendConfirmation([FromBody] ResendConfirmationRequest requestBody, CancellationToken cancellationToken)
    {
        await registrations.ResendConfirmationAsync(Request, requestBody.Email, cancellationToken);
        return Accepted(new { message = "If that address is waiting to be confirmed, a new link is on its way." });
    }

    /// <summary>An applicant's view of their application, from the link in an admin's question.</summary>
    [HttpGet("application")]
    public async Task<IActionResult> Application([FromQuery] string? token, CancellationToken cancellationToken)
        => await registrations.ThreadAsync(token, cancellationToken) is { } thread ? Ok(thread) : NotFound(new { error = "This link is invalid, or the application has been decided." });

    /// <summary>The applicant's answer to an admin's question.</summary>
    [HttpPost("application/reply")]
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

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest requestBody, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestBody.UsernameOrEmail) || string.IsNullOrWhiteSpace(requestBody.Password))
        {
            return ValidationProblem("usernameOrEmail and password are required.");
        }

        var result = await authService.LoginAsync(requestBody.UsernameOrEmail, requestBody.Password, cancellationToken);
        if (!result.Success)
        {
            return result.Code is null
                ? Unauthorized(new { error = result.Error })
                : StatusCode(StatusCodes.Status403Forbidden, new { error = result.Error, code = result.Code });
        }

        return Ok(new { token = result.AccessToken, user = result.User });
    }

    /// <summary>Ends the current session. Always 204.</summary>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        await authService.LogoutAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        return NoContent();
    }

    /// <summary>Changes the signed-in user's password and signs out their other sessions.</summary>
    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest requestBody, CancellationToken cancellationToken)
    {
        if (await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken) is not { } user)
        {
            return Unauthorized();
        }

        var header = Request.Headers.Authorization.ToString();
        return await authService.ChangePasswordAsync(user.Id, requestBody.CurrentPassword ?? string.Empty, requestBody.NewPassword ?? string.Empty, header, cancellationToken) is { } error
            ? BadRequest(new { error })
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
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public sealed record ResendConfirmationRequest(string? Email);
public sealed record ApplicationReplyRequest(string? Token, string? Text);
public sealed record LoginRequest(string UsernameOrEmail, string Password);
public sealed record ForgotPasswordRequest(string UsernameOrEmail);
public sealed record ResetPasswordRequest(string Token, string NewPassword);

