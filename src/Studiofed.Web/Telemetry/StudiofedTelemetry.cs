using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using Npgsql;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Studiofed.Web.Options;

namespace Studiofed.Web.Telemetry;

/// <summary>
/// Studiofed's own spans and metrics (background work that no request covers), and the OpenTelemetry setup:
/// traces, metrics and logs, each exported over OTLP to wherever <see cref="TelemetryOptions"/> says.
/// </summary>
public static partial class StudiofedTelemetry
{
    public const string Name = "Studiofed";

    public static readonly ActivitySource Source = new(Name);
    public static readonly Meter Meter = new(Name);

    /// <summary>Delivery attempts to other servers' inboxes, tagged with their outcome.</summary>
    public static readonly Counter<long> Deliveries = Meter.CreateCounter<long>(
        "studiofed.federation.deliveries", unit: "{delivery}", description: "Attempts to deliver an activity to a remote inbox");

    /// <summary>Paths not worth a trace: probes, and the browser's own telemetry posts.</summary>
    public static bool IsTraced(PathString path)
        => !path.StartsWithSegments("/api/health") && !path.StartsWithSegments("/api/telemetry") && !path.StartsWithSegments("/healthz");

    /// <summary>
    /// A path as traces record it: without the code in an invite's address (<c>/api/auth/invites/{code}</c>, and
    /// <c>/invite/{code}</c>, which a page's link preview asks about), as whoever has the code can sign up. The SPA does
    /// the same (telemetryUrls.js).
    /// </summary>
    public static string RecordedPath(string path) => InviteCode().Replace(path, "$1:code");

    [GeneratedRegex("(/invite/|/api/auth/invites/)[^/]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InviteCode();

    /// <summary>Marks a span as failed with the exception, as the OpenTelemetry conventions describe.</summary>
    public static void Fail(this Activity? activity, Exception exception)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetStatus(ActivityStatusCode.Error, exception.Message);
        activity.SetTag("error.type", exception.GetType().FullName);
        activity.AddException(exception);
    }

    public static WebApplicationBuilder AddStudiofedTelemetry(this WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection(TelemetryOptions.SectionName);
        builder.Services.Configure<TelemetryOptions>(section);
        var options = section.Get<TelemetryOptions>() ?? new TelemetryOptions();
        var traces = options.Resolve("traces", Environment.GetEnvironmentVariable);
        var metrics = options.Resolve("metrics", Environment.GetEnvironmentVariable);
        var logs = options.Resolve("logs", Environment.GetEnvironmentVariable);

        // Console log lines carry the trace and span ids in their scope (shown with IncludeScopes, or the json formatter).
        builder.Logging.Configure(x => x.ActivityTrackingOptions = ActivityTrackingOptions.TraceId | ActivityTrackingOptions.SpanId);
        if (!traces.Enabled && !metrics.Enabled && !logs.Enabled)
        {
            return builder;
        }

        var version = typeof(StudiofedTelemetry).Assembly.GetName().Version?.ToString();
        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(x => x.AddService(options.ServiceName, serviceVersion: version));

        if (traces.Enabled)
        {
            var ratio = Math.Clamp(options.TraceSampleRatio, 0, 1);
            telemetry.WithTracing(x => x
                .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(ratio)))
                .AddSource(Name)
                .AddAspNetCoreInstrumentation(o =>
                {
                    o.Filter = context => IsTraced(context.Request.Path);
                    o.RecordException = true;
                    o.EnrichWithHttpRequest = (activity, request) => activity.SetTag("url.path", RecordedPath(request.PathBase + request.Path));
                })
                .AddHttpClientInstrumentation(o => o.RecordException = true)
                .AddNpgsql()
                .AddOtlpExporter(o => Apply(o, traces)));
        }

        if (metrics.Enabled)
        {
            telemetry.WithMetrics(x => x
                .AddMeter(Name)
                .AddMeter("Npgsql")
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddOtlpExporter(o => Apply(o, metrics)));
        }

        if (logs.Enabled)
        {
            telemetry.WithLogging(
                x => x.AddOtlpExporter(o => Apply(o, logs)),
                o =>
                {
                    o.IncludeFormattedMessage = true;
                    // ASP.NET Core repeats keys across nested scopes, which OTLP sends as duplicate attributes, and
                    // OpenSearch's Data Prepper rejects such records. Trace correlation comes from the span, not scopes.
                    o.IncludeScopes = false;
                });
        }

        return builder;
    }

    private static void Apply(OtlpExporterOptions exporter, TelemetryOptions.Target target)
    {
        exporter.Protocol = target.Protocol;
        if (target.Endpoint is not null)
        {
            exporter.Endpoint = target.Endpoint;
        }

        if (target.Headers is not null)
        {
            exporter.Headers = target.Headers;
        }
    }
}
