using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Studiofed.Web.Options;
using Studiofed.Web.Telemetry;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Browser telemetry: the SPA asks whether to trace, then posts its spans here (same origin, so no CORS), and they
/// go on to the collector. Posts are size-capped and rate-limited per client.
/// </summary>
[ApiController]
[Route("api/telemetry")]
public sealed class TelemetryController(
    IOptions<TelemetryOptions> options,
    IHttpClientFactory httpClientFactory,
    ILogger<TelemetryController> logger) : ControllerBase
{
    public const string HttpClientName = "telemetry";
    public const string RateLimitPolicy = "browser-telemetry";

    /// <summary>Whether the browser should trace, what it calls itself, and how much page activity to keep.</summary>
    [HttpGet("browser")]
    public IActionResult Browser()
    {
        var browser = options.Value.Browser;
        var enabled = browser.Enabled && options.Value.ResolveBrowser(Environment.GetEnvironmentVariable) is not null;
        Response.Headers.CacheControl = "no-cache";
        return Ok(new { enabled, serviceName = browser.ServiceName, sampleRatio = Math.Clamp(browser.SampleRatio, 0, 1) });
    }

    /// <summary>An OTLP/JSON trace export from the browser, passed on to the collector with the SPA's service.name.</summary>
    [HttpPost("v1/traces")]
    [EnableRateLimiting(RateLimitPolicy)]
    public async Task<IActionResult> Traces(CancellationToken cancellationToken)
    {
        var browser = options.Value.Browser;
        if (!browser.Enabled || options.Value.ResolveBrowser(Environment.GetEnvironmentVariable) is not { } target)
        {
            return NotFound();
        }

        if (!string.Equals(Request.ContentType?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        if (Request.ContentLength > browser.MaxBodyBytes)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var body = await ReadAtMostAsync(Request.Body, browser.MaxBodyBytes, cancellationToken);
        if (body is null)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (BrowserTraces.Stamp(body, browser.ServiceName) is not { } stamped)
        {
            return BadRequest();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, target.Endpoint)
        {
            Content = new StringContent(stamped, Encoding.UTF8, new MediaTypeHeaderValue("application/json"))
        };
        foreach (var (name, value) in ParseHeaders(target.Headers))
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        try
        {
            using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("The collector refused browser traces: HTTP {StatusCode}", (int)response.StatusCode);
            }

            return StatusCode(response.IsSuccessStatusCode ? StatusCodes.Status200OK : StatusCodes.Status502BadGateway);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not pass browser traces to the collector at {Endpoint}", target.Endpoint);
            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>OTEL_EXPORTER_OTLP_HEADERS style: <c>key1=value1,key2=value2</c>, values URL-encoded.</summary>
    public static IEnumerable<(string Name, string Value)> ParseHeaders(string? headers)
    {
        foreach (var pair in (headers ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = pair.IndexOf('=');
            if (at > 0)
            {
                yield return (pair[..at].Trim(), Uri.UnescapeDataString(pair[(at + 1)..].Trim()));
            }
        }
    }

    // Null when the body is longer than the limit (a missing or wrong Content-Length doesn't get past it).
    private static async Task<byte[]?> ReadAtMostAsync(Stream body, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
