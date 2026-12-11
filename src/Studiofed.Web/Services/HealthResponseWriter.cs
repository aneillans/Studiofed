using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Studiofed.Web.Services;

public static class HealthResponseWriter
{
    /// <summary>
    /// Writes check names and statuses only. Exception details stay in the logs, not the response.
    /// </summary>
    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsJsonAsync(new
        {
            status = report.Status.ToString().ToLowerInvariant(),
            checks = report.Entries.Select(x => new
            {
                name = x.Key,
                status = x.Value.Status.ToString().ToLowerInvariant(),
                durationMs = Math.Round(x.Value.Duration.TotalMilliseconds, 1)
            })
        });
    }
}
