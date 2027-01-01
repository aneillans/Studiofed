using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Studiofed.Web.Middleware;

namespace Studiofed.Web.Tests;

/// <summary>What errors look like to a client, sent through the real pipeline.</summary>
public sealed class ApiErrorsTests : IAsyncLifetime
{
    private readonly WebApplication _app;
    private readonly HttpClient _client = new();

    public ApiErrorsTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers(options =>
        {
            options.Filters.Add<ImagesBusyFilter>();
            options.ModelBinderProviders.Insert(0, new UtcDateBinderProvider());
        }).AddApplicationPart(typeof(ErrorSamplesController).Assembly);
        builder.Services.AddApiErrors();
        _app = builder.Build();
        _app.UseExceptionHandler();
        _app.MapControllers();
    }

    public async Task InitializeAsync()
    {
        await _app.StartAsync();
        _client.BaseAddress = new Uri(_app.Urls.First());
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Theory]
    [InlineData("unauthorized", 401, "unauthenticated", "Authentication required.")]
    [InlineData("missing", 404, "not_found", "That couldn't be found.")]
    [InlineData("unavailable", 503, "server_error", "The server had a problem. Try again in a moment.")]
    [InlineData("crash", 500, "server_error", "The server had a problem. Try again in a moment.")]
    [InlineData("busy", 503, "server_busy", "The server is busy with other large images. Try again in a minute.")]
    [InlineData("invalid", 400, null, "handle must look like user@server.")]
    [InlineData("own-words", 404, "not_found", "No account found for that handle.")]
    [InlineData("unboostable", 422, "not_boostable", "Only public and unlisted posts can be boosted.")]
    public async Task Errors_CarryWordsAndACode(string path, int status, string? code, string error)
    {
        using var response = await _client.GetAsync($"/error-samples/{path}");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(error, body.GetProperty("error").GetString());
        Assert.Equal(code, body.TryGetProperty("code", out var value) ? value.GetString() : null);
        Assert.Equal(path == "busy" ? 30 : null, response.Headers.RetryAfter?.Delta?.TotalSeconds);
        Assert.DoesNotContain("secret detail", body.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2026-01-01T10:00:00Z", "2026-01-01T10:00:00.0000000+00:00")]
    [InlineData("2026-01-01T11:00:00%2B01:00", "2026-01-01T10:00:00.0000000+00:00")]
    [InlineData("2026-01-01T05:00:00-05:00", "2026-01-01T10:00:00.0000000+00:00")]
    [InlineData("2026-01-01T10:00:00.1234567Z", "2026-01-01T10:00:00.1234567+00:00")]
    [InlineData("2026-01-01T10:00:00", "2026-01-01T10:00:00.0000000+00:00")]
    [InlineData("", "none")]
    public async Task Dates_AreReadAsUtc(string before, string expected)
        => Assert.Equal(expected, await _client.GetStringAsync($"/error-samples/date?before={before}"));

    [Theory]
    [InlineData("2026-01-01T11:00:00+01:00")]
    [InlineData("yesterday")]
    public async Task ADateThatCantBeRead_Gets400_SayingHowToWriteIt(string before)
    {
        using var response = await _client.GetAsync($"/error-samples/date?before={before}");

        Assert.Equal(400, (int)response.StatusCode);
        Assert.Contains("%2B", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }
}

[ApiController]
[Route("error-samples")]
public sealed class ErrorSamplesController : ControllerBase
{
    [HttpGet("unauthorized")] public IActionResult Refused() => Unauthorized();
    [HttpGet("missing")] public IActionResult Missing() => NotFound();
    [HttpGet("unavailable")] public IActionResult Unavailable() => StatusCode(StatusCodes.Status503ServiceUnavailable);
    [HttpGet("crash")] public IActionResult Crash() => throw new InvalidOperationException("secret detail");
    [HttpGet("busy")] public IActionResult Busy() => throw new Services.ImagesBusyException();
    [HttpGet("invalid")] public IActionResult Invalid() => ValidationProblem("handle must look like user@server.");
    [HttpGet("date")] public string Date([FromQuery] DateTimeOffset? before = null) => before?.ToString("O") ?? "none";
    [HttpGet("own-words")] public IActionResult OwnWords() => NotFound(ApiErrors.NotFound("No account found for that handle."));
    [HttpGet("unboostable")] public IActionResult Unboostable() => UnprocessableEntity(ApiErrors.NotBoostable);
}
