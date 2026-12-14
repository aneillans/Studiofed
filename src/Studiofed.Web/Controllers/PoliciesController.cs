using Studiofed.Web.Middleware;
using Microsoft.AspNetCore.Mvc;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>The server rules, about text, privacy policy and terms of service, readable by anyone.</summary>
[ApiController]
[Route("api/instance")]
public sealed class PoliciesController(Policies policies, PublicUrls urls) : ControllerBase
{
    [HttpGet("rules")]
    [AppScope(AppScopes.Read)]
    public async Task<IActionResult> Rules(CancellationToken cancellationToken) => Ok(await policies.ListRulesAsync(cancellationToken));

    /// <summary>The about text, the privacy policy (the built-in one until an admin writes their own) or the terms of service.</summary>
    [HttpGet("{slug:regex(^(about|privacy-policy|terms-of-service)$)}")]
    [AppScope(AppScopes.Read)]
    public async Task<IActionResult> Page(string slug, CancellationToken cancellationToken)
        => Ok(await policies.GetPageAsync(slug, urls.HandleDomain(Request), cancellationToken));
}

/// <summary>Editing the server rules and policy pages (ops token or an admin's bearer token).</summary>
[ApiController]
[Route("api/ops")]
public sealed class OpsPoliciesController(IOpsAuthService opsAuth, Policies policies, PublicUrls urls) : ControllerBase
{
    [HttpGet("rules")]
    public async Task<IActionResult> Rules(CancellationToken cancellationToken)
        => await opsAuth.IsAuthorizedAsync(Request, cancellationToken) ? Ok(await policies.ListRulesAsync(cancellationToken)) : Unauthorized();

    [HttpPost("rules")]
    public async Task<IActionResult> AddRule([FromBody] RuleEdit body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var (rule, error) = await policies.AddRuleAsync(body, cancellationToken);
        return error is null ? Ok(rule) : BadRequest(new { message = error });
    }

    [HttpPut("rules/{id:guid}")]
    public async Task<IActionResult> UpdateRule(Guid id, [FromBody] RuleEdit body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var (rule, error) = await policies.UpdateRuleAsync(id, body, cancellationToken);
        return error is not null ? BadRequest(new { message = error }) : rule is null ? NotFound() : Ok(rule);
    }

    [HttpDelete("rules/{id:guid}")]
    public async Task<IActionResult> DeleteRule(Guid id, CancellationToken cancellationToken)
        => !await opsAuth.IsAuthorizedAsync(Request, cancellationToken) ? Unauthorized()
            : await policies.DeleteRuleAsync(id, cancellationToken) ? NoContent() : NotFound();

    /// <summary>Reorders the rules: <c>ids</c> lists every rule once, first to last.</summary>
    [HttpPut("rules/order")]
    public async Task<IActionResult> ReorderRules([FromBody] RuleOrderRequest body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        return await policies.ReorderRulesAsync(body.Ids ?? [], cancellationToken) is { } error
            ? BadRequest(new { message = error })
            : Ok(await policies.ListRulesAsync(cancellationToken));
    }

    /// <summary>
    /// Saves the privacy policy or terms of service. For the terms, <c>effectiveDate</c> and <c>changelog</c> are
    /// shown on the page, and <c>notifyUsers</c> emails every account about the change.
    /// </summary>
    [HttpPut("pages/{slug}")]
    public async Task<IActionResult> SavePage(string slug, [FromBody] PolicyPageEdit body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (!PolicyPages.IsKnown(slug))
        {
            return NotFound();
        }

        var (page, error) = await policies.SavePageAsync(slug, body, urls.Absolute(Request, "/" + slug), cancellationToken);
        return error is null ? Ok(page) : BadRequest(new { message = error });
    }
}

public sealed record RuleOrderRequest(Guid[]? Ids);
