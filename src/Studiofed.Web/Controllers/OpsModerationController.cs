using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Server-wide domain blocks (ops token or an admin's bearer token), and lifting user blocks (staff). User blocks are
/// added through <see cref="OpsController"/>.
/// </summary>
[ApiController]
[Route("api/ops/moderation")]
public sealed class OpsModerationController(IOpsAuthService opsAuth, AppDbContext db, DomainBlocks domainBlocks, PublicUrls urls) : ControllerBase
{
    /// <summary>The blocked domains, A to Z; <c>q</c> keeps those containing it.</summary>
    [HttpGet("blocked-domains")]
    public async Task<IActionResult> ListBlockedDomains([FromQuery] string? q = null, [FromQuery] int limit = 200, CancellationToken cancellationToken = default)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var query = db.BlockedDomains.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim().ToLowerInvariant();
            query = query.Where(x => x.Domain.Contains(text));
        }

        var rows = await query.OrderBy(x => x.Domain).Take(Math.Clamp(limit, 1, DomainBlocks.MaxImportRows)).ToListAsync(cancellationToken);
        return Ok(new { total = await query.CountAsync(cancellationToken), blocks = rows.Select(DomainBlockView.From) });
    }

    /// <summary>Blocks a domain and its subdomains. Suspending one queues the removal of what is kept from it.</summary>
    [HttpPost("blocked-domains")]
    public async Task<IActionResult> BlockDomain([FromBody] BlockDomainRequest body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (DomainBlocks.ParseSeverity(body.Severity) is not { } severity)
        {
            return BadRequest(new { message = "severity must be suspend, silence or noop." });
        }

        var (block, error) = await domainBlocks.AddAsync(
            new DomainBlockEdit(body.Domain, severity, body.Reason, body.PublicComment, body.RejectMedia, body.RejectReports, body.Obfuscate),
            urls.Base(Request),
            cancellationToken);
        if (block is not null)
        {
            return Ok(DomainBlockView.From(block));
        }

        return error!.Contains("already blocked", StringComparison.Ordinal) ? Conflict(new { message = error }) : BadRequest(new { message = error });
    }

    /// <summary>What importing a block list would do, saving nothing: the admin page shows this before importing.</summary>
    [HttpPost("blocked-domains/import/preview")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<IActionResult> PreviewImport([FromBody] ImportDomainBlocksRequest body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var (preview, error) = await domainBlocks.PreviewImportAsync(body.Csv ?? string.Empty, cancellationToken);
        return preview is null ? BadRequest(new { message = error }) : Ok(preview);
    }

    /// <summary>Imports a block list in Mastodon's CSV format, or a plain list of domains: all of it, or the <c>domains</c> given.</summary>
    [HttpPost("blocked-domains/import")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<IActionResult> ImportBlockedDomains([FromBody] ImportDomainBlocksRequest body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var (result, error) = await domainBlocks.ImportAsync(body.Csv ?? string.Empty, body.FileName, urls.Base(Request), body.Domains, cancellationToken);
        return result is null ? BadRequest(new { message = error }) : Ok(result);
    }

    /// <summary>Lifts a domain block. What a suspension removed stays removed.</summary>
    [HttpDelete("blocked-domains/{id:guid}")]
    public async Task<IActionResult> UnblockDomain(Guid id, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        return await domainBlocks.RemoveAsync(id, cancellationToken) ? NoContent() : NotFound();
    }

    /// <summary>Who sees the list of blocked servers on the about page, and who sees the reasons.</summary>
    [HttpGet("domain-block-settings")]
    public async Task<IActionResult> GetDomainBlockSettings(CancellationToken cancellationToken)
        => await opsAuth.IsAuthorizedAsync(Request, cancellationToken) ? Ok(await domainBlocks.GetSettingsAsync(cancellationToken)) : Unauthorized();

    [HttpPut("domain-block-settings")]
    public async Task<IActionResult> SaveDomainBlockSettings([FromBody] DomainBlockSettings body, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var error = await domainBlocks.SaveSettingsAsync(body, cancellationToken);
        return error is null ? Ok(await domainBlocks.GetSettingsAsync(cancellationToken)) : BadRequest(new { message = error });
    }

    [HttpDelete("blocked-users/{id:guid}")]
    public async Task<IActionResult> UnblockUser(Guid id, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsStaffAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var row = await db.BlockedUsers.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null)
        {
            return NotFound();
        }

        db.BlockedUsers.Remove(row);
        await db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }
}

/// <summary>A domain block; <c>severity</c> is suspend (the default), silence or noop, as on Mastodon.</summary>
public sealed record BlockDomainRequest(
    string? Domain,
    string? Severity = null,
    string? Reason = null,
    string? PublicComment = null,
    bool RejectMedia = false,
    bool RejectReports = false,
    bool Obfuscate = false);

public sealed record ImportDomainBlocksRequest(string? Csv, string? FileName, IReadOnlyList<string>? Domains = null);

/// <summary>The servers blocked here, for the about page, as far as the admin has chosen to show them.</summary>
[ApiController]
[Route("api/instance/domain-blocks")]
public sealed class DomainBlocksController(DomainBlocks domainBlocks, IAuthService authService) : ControllerBase
{
    /// <summary>
    /// The suspended and limited servers, or 404 when they aren't shown to this visitor (Mastodon's
    /// <c>show_domain_blocks</c>: disabled, users or all). <c>comment</c> is there only when the reasons are shown.
    /// </summary>
    [HttpGet]
    [Middleware.AppScope(Models.AppScopes.Read)]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        var list = await domainBlocks.PublicListAsync(viewer is not null, cancellationToken);
        return list is null ? NotFound() : Ok(list);
    }
}
