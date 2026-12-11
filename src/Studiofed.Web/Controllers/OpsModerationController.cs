using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>Lifting blocks (ops token or an admin's bearer token). Blocks are added through <see cref="OpsController"/>.</summary>
[ApiController]
[Route("api/ops/moderation")]
public sealed class OpsModerationController(IOpsAuthService opsAuth, AppDbContext db) : ControllerBase
{
    [HttpDelete("blocked-domains/{id:guid}")]
    public async Task<IActionResult> UnblockDomain(Guid id, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var row = await db.BlockedDomains.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null)
        {
            return NotFound();
        }

        db.BlockedDomains.Remove(row);
        await db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    [HttpDelete("blocked-users/{id:guid}")]
    public async Task<IActionResult> UnblockUser(Guid id, CancellationToken cancellationToken)
    {
        if (!await opsAuth.IsAuthorizedAsync(Request, cancellationToken))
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
