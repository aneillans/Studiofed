using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Studiofed.Web.Services;

namespace Studiofed.Web.Middleware;

/// <summary>
/// Admins must sign in with two factors. An admin without them can sign in, but until they set up an authenticator
/// app or a passkey every API call answers 403 with code <c>two_factor_enrolment_required</c>, except the account and
/// sign-in endpoints (which hold the setup) and public instance information.
/// </summary>
public sealed class TwoFactorEnrolmentFilter(IAuthService authService) : IAsyncActionFilter
{
    public const string Code = "two_factor_enrolment_required";

    private static readonly string[] Allowed = ["/api/auth", "/api/instance", "/api/telemetry"];

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (!request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            || Allowed.Any(prefix => request.Path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
            || string.IsNullOrEmpty(request.Headers.Authorization.ToString()))
        {
            await next();
            return;
        }

        var user = await authService.GetUserFromBearerTokenAsync(request.Headers.Authorization.ToString(), context.HttpContext.RequestAborted);
        if (user?.TwoFactorRequired == true)
        {
            context.Result = new ObjectResult(new { error = "Admins must set up two-factor sign-in first, in Settings.", code = Code })
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        await next();
    }
}
