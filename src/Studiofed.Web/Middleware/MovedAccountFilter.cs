using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Studiofed.Web.Services;

namespace Studiofed.Web.Middleware;

/// <summary>
/// A moved account is read-only, as on Mastodon (a moved user isn't <c>functional?</c>): it can sign in and look
/// around, change its password, manage its move or delete itself, but not post, follow, like, comment or change its
/// albums. Any other change through the user API answers 403 until the move is cancelled.
/// </summary>
public sealed class MovedAccountFilter(IAuthService authService) : IAsyncActionFilter
{
    // What a moved account can still change.
    private static readonly string[] Allowed =
    [
        "/api/auth",
        "/api/profile/migration",
        "/api/profile/aliases",
        "/api/profile/move",
        "/api/profile/delete",
        "/api/settings",
        "/api/ops"
    ];

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method)
            || !request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            || Allowed.Any(prefix => request.Path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
            || string.IsNullOrEmpty(request.Headers.Authorization.ToString()))
        {
            await next();
            return;
        }

        var user = await authService.GetUserFromBearerTokenAsync(request.Headers.Authorization.ToString(), context.HttpContext.RequestAborted);
        if (user?.MovedToUri is not null)
        {
            context.Result = new ObjectResult(new { error = "This account has moved. Cancel the move in Settings to use it here again." })
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        await next();
    }
}
