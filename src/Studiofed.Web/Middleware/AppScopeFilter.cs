using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Studiofed.Web.Services;

namespace Studiofed.Web.Middleware;

/// <summary>
/// The scopes an app's token needs for a controller's actions: <see cref="Read"/> for GET and HEAD, <see cref="Write"/>
/// for the rest. Leave one out to keep apps away from those actions. <see cref="AppScopeAttribute"/> on an action
/// overrides it.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AppScopesAttribute : Attribute
{
    public string? Read { get; init; }
    public string? Write { get; init; }
}

/// <summary>
/// The scope an app's token needs for this action, whatever its controller says. Any of <paramref name="alternatives"/>
/// will do instead.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AppScopeAttribute(string scope, params string[] alternatives) : Attribute
{
    public IReadOnlyList<string> Scopes { get; } = [scope, .. alternatives];
}

/// <summary>
/// Keeps app and personal tokens to what they were granted. An action is open to them only when it (or its
/// controller, see <see cref="AppScopesAttribute"/>) names a scope, so everything else (the admin and ops API,
/// password, email, sessions, apps and tokens, invites, moving or deleting the account) answers 403 to them. Session
/// tokens from signing in aren't affected.
/// </summary>
public sealed class AppScopeFilter(AppAuthorizations apps) : IAsyncActionFilter
{
    // The scopes the request's app token holds, for actions that answer differently by scope (see Grants).
    private const string GrantedKey = "studiofed.app-scopes";

    /// <summary>
    /// Whether the request may do what <paramref name="scope"/> allows. Always true for session tokens and anyone signed
    /// out: only an app or personal token is held to its scopes.
    /// </summary>
    public static bool Grants(HttpContext http, string scope) =>
        http.Items[GrantedKey] is not string[] granted || Models.AppScopes.Grants(granted, scope);

    /// <summary>The 403 a token gets for lacking <paramref name="scope"/> (RFC 6750 §3.1).</summary>
    public static IActionResult InsufficientScope(HttpContext http, string scope)
    {
        http.Response.Headers.WWWAuthenticate = $"Bearer error=\"insufficient_scope\", scope=\"{scope}\"";
        return new ObjectResult(new { error = "insufficient_scope", scope }) { StatusCode = StatusCodes.Status403Forbidden };
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var header = context.HttpContext.Request.Headers.Authorization.ToString();
        if (!AppAuthorizations.IsAppToken(header))
        {
            await next();
            return;
        }

        var token = await apps.FindActiveAsync(header, context.HttpContext.RequestAborted);
        if (token is null)
        {
            // Unknown, expired or revoked: the action answers as it does to anyone signed out.
            await next();
            return;
        }

        var accepted = AcceptedScopes(context.ActionDescriptor, context.HttpContext.Request.Method);
        if (accepted is null)
        {
            context.Result = new ObjectResult(new { error = "Apps can't use this part of the API." }) { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }

        var granted = Models.AppScopes.Split(token.Scopes);
        if (!accepted.Any(scope => Models.AppScopes.Grants(granted, scope)))
        {
            // A scope list in the header means all of them, so name just the first of the alternatives.
            context.Result = InsufficientScope(context.HttpContext, accepted[0]);
            return;
        }

        context.HttpContext.Items[GrantedKey] = granted;

        await apps.TouchAsync(token, context.HttpContext.RequestAborted);
        await next();
    }

    /// <summary>The scopes, any one of which lets a token use the action; null when apps can't use it.</summary>
    public static IReadOnlyList<string>? AcceptedScopes(ActionDescriptor action, string method)
    {
        if (action is not ControllerActionDescriptor descriptor)
        {
            return null;
        }

        if (descriptor.MethodInfo.GetCustomAttribute<AppScopeAttribute>() is { } own)
        {
            return own.Scopes;
        }

        var scopes = descriptor.ControllerTypeInfo.GetCustomAttribute<AppScopesAttribute>();
        return (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) ? scopes?.Read : scopes?.Write) is { } scope ? [scope] : null;
    }
}
