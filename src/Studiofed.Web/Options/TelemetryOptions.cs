using OpenTelemetry.Exporter;

namespace Studiofed.Web.Options;

/// <summary>Where an OTLP exporter sends: an endpoint, its protocol and extra headers (such as an API key).</summary>
public class OtlpTargetOptions
{
    /// <summary>
    /// The collector's address. For <c>grpc</c>, its gRPC port (http://collector:4317). For <c>http/protobuf</c>,
    /// a shared endpoint is the base (http://collector:4318), with /v1/traces, /v1/metrics or /v1/logs added per
    /// signal; a signal's own endpoint is used as it is.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>
    /// <c>grpc</c> or <c>http/protobuf</c>. Unset inherits: from <see cref="TelemetryOptions.Otlp"/>, then the standard
    /// OTEL_EXPORTER_OTLP_{SIGNAL}_PROTOCOL / OTEL_EXPORTER_OTLP_PROTOCOL variables, then grpc.
    /// </summary>
    public string? Protocol { get; set; }

    /// <summary>Headers sent with every export, as OTEL_EXPORTER_OTLP_HEADERS: <c>key1=value1,key2=value2</c>.</summary>
    public string? Headers { get; set; }
}

/// <summary>One signal's export: on or off, and where to, overriding <see cref="TelemetryOptions.Otlp"/>.</summary>
public sealed class TelemetrySignalOptions : OtlpTargetOptions
{
    /// <summary>
    /// Unset: on when an endpoint is configured for the signal (here, in <see cref="TelemetryOptions.Otlp"/>, or in
    /// the standard OTEL_EXPORTER_OTLP_ENDPOINT / OTEL_EXPORTER_OTLP_{SIGNAL}_ENDPOINT variables).
    /// </summary>
    public bool? Enabled { get; set; }
}

/// <summary>Browser traces: the SPA posts them to the API, which passes them on to a collector.</summary>
public sealed class BrowserTelemetryOptions
{
    public bool Enabled { get; set; }

    /// <summary>The service.name every browser span is given, whatever the browser sent.</summary>
    public string ServiceName { get; set; } = "studiofed-spa";

    /// <summary>
    /// The collector's OTLP/HTTP traces address (http://collector:4318/v1/traces). Unset: the traces endpoint, when
    /// traces go over http/protobuf. Browser traces are OTLP/JSON, so a gRPC-only target needs this set.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>Headers for the collector, as <see cref="OtlpTargetOptions.Headers"/>. Unset: the traces headers.</summary>
    public string? Headers { get; set; }

    /// <summary>Share of page activity (API calls) the browser traces, 0 to 1. Errors are always sent.</summary>
    public double SampleRatio { get; set; } = 1.0;

    /// <summary>Largest batch one browser may post.</summary>
    public int MaxBodyBytes { get; set; } = 512 * 1024;

    /// <summary>Batches one client address may post a minute.</summary>
    public int RequestsPerMinute { get; set; } = 60;
}

public sealed class TelemetryOptions
{
    public const string SectionName = "Telemetry";

    public string ServiceName { get; set; } = "studiofed-api";

    /// <summary>The default target for every signal.</summary>
    public OtlpTargetOptions Otlp { get; set; } = new();

    public TelemetrySignalOptions Traces { get; set; } = new();
    public TelemetrySignalOptions Metrics { get; set; } = new();
    public TelemetrySignalOptions Logs { get; set; } = new();

    /// <summary>Share of new traces kept, 0 to 1. A trace the caller (such as the browser) sampled is always kept.</summary>
    public double TraceSampleRatio { get; set; } = 1.0;

    public BrowserTelemetryOptions Browser { get; set; } = new();

    /// <summary>What a signal resolves to: whether it's exported, and the endpoint, protocol and headers to use.</summary>
    public sealed record Target(bool Enabled, Uri? Endpoint, OtlpExportProtocol Protocol, string? Headers);

    /// <param name="signal">traces, metrics or logs.</param>
    /// <param name="environment">Reads an environment variable (the standard OTEL_* ones).</param>
    public Target Resolve(string signal, Func<string, string?> environment)
    {
        var own = signal switch
        {
            "traces" => Traces,
            "metrics" => Metrics,
            "logs" => Logs,
            _ => throw new ArgumentOutOfRangeException(nameof(signal), signal, "traces, metrics or logs")
        };

        var protocol = ParseProtocol(Blank(own.Protocol) ?? Blank(Otlp.Protocol)
            ?? environment($"OTEL_EXPORTER_OTLP_{signal.ToUpperInvariant()}_PROTOCOL") ?? environment("OTEL_EXPORTER_OTLP_PROTOCOL"));
        Uri? endpoint = null;
        if (Absolute(own.Endpoint) is { } signalEndpoint)
        {
            endpoint = signalEndpoint;
        }
        else if (Absolute(Otlp.Endpoint) is { } shared)
        {
            endpoint = protocol == OtlpExportProtocol.HttpProtobuf
                ? new Uri($"{shared.ToString().TrimEnd('/')}/v1/{signal}")
                : shared;
        }

        // Left unset, the exporter reads the standard variables itself.
        var fromEnvironment = !string.IsNullOrWhiteSpace(environment("OTEL_EXPORTER_OTLP_ENDPOINT"))
                              || !string.IsNullOrWhiteSpace(environment($"OTEL_EXPORTER_OTLP_{signal.ToUpperInvariant()}_ENDPOINT"));
        var enabled = own.Enabled ?? (endpoint is not null || fromEnvironment);
        return new Target(enabled, endpoint, protocol, Blank(own.Headers) ?? Blank(Otlp.Headers));
    }

    /// <summary>Where browser traces go, or null when they can't be sent anywhere (OTLP/JSON needs an HTTP target).</summary>
    public (Uri Endpoint, string? Headers)? ResolveBrowser(Func<string, string?> environment)
    {
        if (Absolute(Browser.Endpoint) is { } own)
        {
            return (own, Blank(Browser.Headers) ?? Resolve("traces", environment).Headers);
        }

        var traces = Resolve("traces", environment);
        return traces is { Protocol: OtlpExportProtocol.HttpProtobuf, Endpoint: { } endpoint }
            ? (endpoint, Blank(Browser.Headers) ?? traces.Headers)
            : null;
    }

    public static OtlpExportProtocol ParseProtocol(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "grpc" => OtlpExportProtocol.Grpc,
        "http/protobuf" or "http" or "httpprotobuf" => OtlpExportProtocol.HttpProtobuf,
        _ => throw new InvalidOperationException($"Telemetry protocol \"{value}\" isn't grpc or http/protobuf.")
    };

    private static Uri? Absolute(string? value)
        => Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? uri : null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
