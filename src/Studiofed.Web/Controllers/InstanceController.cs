using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Controllers;

[ApiController]
public sealed class InstanceController(
    IInstanceStatsRepository instanceStatsRepository,
    IConfiguration configuration,
    PublicUrls urls,
    Microsoft.Extensions.Options.IOptions<Studiofed.Web.Options.RegistrationOptions>? registration = null,
    Branding? branding = null) : ControllerBase
{
    // Container builds bake the release version into APP_VERSION; local runs fall back to a dev marker.
    private string SoftwareVersion => SoftwareVersionFrom(configuration);

    public static string SoftwareVersionFrom(IConfiguration configuration)
        => configuration["APP_VERSION"] is { Length: > 0 } version ? version : "0.0.0-dev";

    /// <summary>The software and version this server runs, for the web app's footer.</summary>
    [HttpGet("/api/instance/version")]
    [AppScope(AppScopes.Read)]
    public IActionResult Version() => Ok(new { software = "studiofed", version = SoftwareVersion, source = SourceUrl });

    public const string SourceUrl = "https://github.com/aneillans/Studiofed";

    /// <summary>The server as Mastodon's v2 instance entity, with its contact account and email (see <see cref="MastodonInstance"/>).</summary>
    [HttpGet("/api/v2/instance")]
    [AppScope(AppScopes.Read)]
    public async Task<IActionResult> MastodonV2([FromServices] MastodonInstance instance, CancellationToken cancellationToken)
        => Ok(await instance.V2Async(Request, cancellationToken));

    /// <summary>The server as Mastodon's older v1 instance entity, which crawlers and apps still ask for.</summary>
    [HttpGet("/api/v1/instance")]
    [AppScope(AppScopes.Read)]
    public async Task<IActionResult> MastodonV1([FromServices] MastodonInstance instance, CancellationToken cancellationToken)
        => Ok(await instance.V1Async(Request, cancellationToken));

    [HttpGet("/.well-known/nodeinfo")]
    public IActionResult NodeInfoDiscovery()
    {
        var payload = new
        {
            links = new[]
            {
                new
                {
                    rel = "http://nodeinfo.diaspora.software/ns/schema/2.0",
                    href = urls.Absolute(Request, "/nodeinfo/2.0")
                }
            }
        };

        return Ok(payload);
    }

    [HttpGet("/nodeinfo/2.0")]
    public async Task<IActionResult> NodeInfo(CancellationToken cancellationToken)
    {
        var (userCount, postCount, localCommentCount) = await instanceStatsRepository.GetStatsAsync(cancellationToken);
        var payload = new
        {
            version = "2.0",
            software = new
            {
                name = "studiofed",
                version = SoftwareVersion
            },
            protocols = new[] { "activitypub" },
            services = new
            {
                inbound = Array.Empty<string>(),
                outbound = Array.Empty<string>()
            },
            // As Mastodon: true unless registration is closed (approval still counts as open).
            openRegistrations = (registration?.Value.Mode ?? Studiofed.Web.Options.RegistrationMode.Closed) != Studiofed.Web.Options.RegistrationMode.Closed,
            usage = new
            {
                users = new
                {
                    total = userCount,
                    activeMonth = userCount,
                    activeHalfyear = userCount
                },
                localPosts = postCount,
                localComments = localCommentCount
            },
            // As Mastodon: the server's own name, which other servers' software lists show.
            metadata = new { nodeName = branding is null ? Branding.DefaultName : await branding.NameAsync(cancellationToken) }
        };

        return Ok(payload);
    }
}

