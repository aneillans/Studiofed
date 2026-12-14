using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Controllers;

/// <summary>Instance statistics for the admin overview. Moderators see them too.</summary>
[ApiController]
[Route("api/ops/stats")]
public sealed class OpsStatsController(IOpsAuthService opsAuth, InstanceStatistics statistics) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken = default)
    {
        if (!await opsAuth.IsStaffAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        return Ok(await statistics.GetAsync(DateTimeOffset.UtcNow, cancellationToken));
    }
}
