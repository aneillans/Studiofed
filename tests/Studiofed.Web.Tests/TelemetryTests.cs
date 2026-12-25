using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Exporter;
using Studiofed.Web.Controllers;
using Studiofed.Web.Options;
using Studiofed.Web.Telemetry;

namespace Studiofed.Web.Tests;

/// <summary>Where each signal is exported, and the relay that passes browser traces on to the collector.</summary>
public sealed class TelemetryTests
{
    private static readonly Func<string, string?> NoEnvironment = _ => null;

    [Theory]
    [InlineData("/api/auth/invites/s3cret", "/api/auth/invites/:code")]
    [InlineData("/api/embed/head/invite/s3cret", "/api/embed/head/invite/:code")]
    [InlineData("/api/embed/head/Invite/s3cret/", "/api/embed/head/Invite/:code/")]
    [InlineData("/api/invites/6f1c", "/api/invites/6f1c")]
    [InlineData("/api/images", "/api/images")]
    [InlineData("/", "/")]
    public void RecordedPath_LeavesOutInviteCodes(string path, string recorded)
        => Assert.Equal(recorded, StudiofedTelemetry.RecordedPath(path));

    [Fact]
    public void Resolve_IsOff_WithNothingConfigured()
    {
        var options = new TelemetryOptions();

        Assert.All(new[] { "traces", "metrics", "logs" }, signal => Assert.False(options.Resolve(signal, NoEnvironment).Enabled));
    }

    [Fact]
    public void Resolve_SharedGrpcEndpoint_GoesToEverySignalAsItIs()
    {
        var options = new TelemetryOptions { Otlp = { Endpoint = "http://collector:4317", Headers = "x-key=abc" } };

        var traces = options.Resolve("traces", NoEnvironment);

        Assert.Equal(new TelemetryOptions.Target(true, new Uri("http://collector:4317"), OtlpExportProtocol.Grpc, "x-key=abc"), traces);
        Assert.Equal(new Uri("http://collector:4317"), options.Resolve("logs", NoEnvironment).Endpoint);
    }

    [Fact]
    public void Resolve_SharedHttpEndpoint_GetsEachSignalsPath()
    {
        var options = new TelemetryOptions { Otlp = { Endpoint = "http://collector:4318/", Protocol = "http/protobuf" } };

        Assert.Equal(new Uri("http://collector:4318/v1/traces"), options.Resolve("traces", NoEnvironment).Endpoint);
        Assert.Equal(new Uri("http://collector:4318/v1/metrics"), options.Resolve("metrics", NoEnvironment).Endpoint);
        Assert.Equal(new Uri("http://collector:4318/v1/logs"), options.Resolve("logs", NoEnvironment).Endpoint);
        Assert.Equal(OtlpExportProtocol.HttpProtobuf, options.Resolve("logs", NoEnvironment).Protocol);
    }

    [Fact]
    public void Resolve_ASignalsOwnSettings_WinAndCanTurnItOff()
    {
        var options = new TelemetryOptions
        {
            Otlp = { Endpoint = "http://collector:4317", Headers = "x-key=shared" },
            Logs = { Endpoint = "https://logs.example/ingest/v1/logs", Protocol = "http/protobuf", Headers = "x-key=logs" },
            Metrics = { Enabled = false }
        };

        var logs = options.Resolve("logs", NoEnvironment);

        Assert.Equal(new TelemetryOptions.Target(true, new Uri("https://logs.example/ingest/v1/logs"), OtlpExportProtocol.HttpProtobuf, "x-key=logs"), logs);
        Assert.False(options.Resolve("metrics", NoEnvironment).Enabled);
        Assert.Equal(OtlpExportProtocol.Grpc, options.Resolve("traces", NoEnvironment).Protocol);
    }

    [Fact]
    public void Resolve_TheStandardVariables_TurnSignalsOn_AndSetTheProtocol()
    {
        var environment = new Dictionary<string, string>
        {
            ["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"] = "http://collector:4318/v1/traces",
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf"
        };
        var options = new TelemetryOptions();

        var traces = options.Resolve("traces", x => environment.GetValueOrDefault(x));

        // The exporter reads the endpoint itself; Studiofed only decides to turn it on.
        Assert.Equal((true, (Uri?)null, OtlpExportProtocol.HttpProtobuf), (traces.Enabled, traces.Endpoint, traces.Protocol));
        Assert.False(options.Resolve("logs", x => environment.GetValueOrDefault(x)).Enabled);
        Assert.True(new TelemetryOptions { Logs = { Enabled = true } }.Resolve("logs", NoEnvironment).Enabled);
    }

    [Fact]
    public void Resolve_RefusesAnUnknownProtocol()
        => Assert.Throws<InvalidOperationException>(() => new TelemetryOptions { Otlp = { Protocol = "udp" } }.Resolve("traces", NoEnvironment));

    [Fact]
    public void ResolveBrowser_UsesItsOwnEndpoint_OrHttpTraces_ButNotGrpc()
    {
        Assert.Null(new TelemetryOptions { Otlp = { Endpoint = "http://collector:4317" } }.ResolveBrowser(NoEnvironment));

        var http = new TelemetryOptions { Otlp = { Endpoint = "http://collector:4318", Protocol = "http/protobuf", Headers = "x-key=abc" } };
        Assert.Equal((new Uri("http://collector:4318/v1/traces"), "x-key=abc"), http.ResolveBrowser(NoEnvironment));

        var own = new TelemetryOptions { Otlp = { Endpoint = "http://collector:4317", Headers = "x-key=abc" }, Browser = { Endpoint = "http://edge:4318/v1/traces" } };
        Assert.Equal((new Uri("http://edge:4318/v1/traces"), "x-key=abc"), own.ResolveBrowser(NoEnvironment));
    }

    [Fact]
    public void Stamp_SetsEveryResourcesServiceName()
    {
        var json = """
            {"resourceSpans":[
              {"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"studiofed-api"}},{"key":"browser.language","value":{"stringValue":"en"}}]},"scopeSpans":[{"spans":[{"name":"GET"}]}]},
              {"scopeSpans":[]}
            ]}
            """;

        var stamped = BrowserTraces.Stamp(Encoding.UTF8.GetBytes(json), "studiofed-spa");

        using var document = JsonDocument.Parse(stamped!);
        var resources = document.RootElement.GetProperty("resourceSpans").EnumerateArray().Select(x => x.GetProperty("resource").GetProperty("attributes")).ToList();
        Assert.All(resources, attributes => Assert.Equal(
            ["studiofed-spa"],
            attributes.EnumerateArray().Where(a => a.GetProperty("key").GetString() == "service.name").Select(a => a.GetProperty("value").GetProperty("stringValue").GetString())));
        Assert.Contains(resources[0].EnumerateArray(), a => a.GetProperty("key").GetString() == "browser.language");
        Assert.Equal("GET", document.RootElement.GetProperty("resourceSpans")[0].GetProperty("scopeSpans")[0].GetProperty("spans")[0].GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"resourceSpans":{}}""")]
    [InlineData("""{"resourceSpans":[1]}""")]
    public void Stamp_RefusesWhatIsntATraceExport(string json)
        => Assert.Null(BrowserTraces.Stamp(Encoding.UTF8.GetBytes(json), "studiofed-spa"));

    [Fact]
    public void ParseHeaders_ReadsTheStandardFormat()
        => Assert.Equal(
            [("x-key", "a b"), ("Authorization", "Basic YWI6Yw==")],
            TelemetryController.ParseHeaders(" x-key = a%20b ,Authorization=Basic YWI6Yw==,broken,"));

    [Theory]
    [InlineData("/api/health/live", false)]
    [InlineData("/api/telemetry/v1/traces", false)]
    [InlineData("/healthz", false)]
    [InlineData("/api/images", true)]
    [InlineData("/users/andy/inbox", true)]
    public void IsTraced_LeavesOutProbesAndBrowserTelemetry(string path, bool traced)
        => Assert.Equal(traced, StudiofedTelemetry.IsTraced(new PathString(path)));

    [Fact]
    public void Fail_MarksTheSpanWithTheException()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = x => x.Name == StudiofedTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        using var span = StudiofedTelemetry.Source.StartActivity("test");
        span.Fail(new InvalidOperationException("boom"));

        Assert.Equal((ActivityStatusCode.Error, "boom"), (span!.Status, span.StatusDescription));
        Assert.Equal("System.InvalidOperationException", span.GetTagItem("error.type"));
        Assert.Contains(span.Events, x => x.Name == "exception");
    }

    private static ActivityListener Listen()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = x => x.Name is StudiofedTelemetry.Name or "test",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    [Fact]
    public async Task QueuedActivities_RememberTheTraceTheyWereQueuedIn()
    {
        using var listener = Listen();
        using var source = new ActivitySource("test");
        await using var db = TestInbox.NewDb();

        using (var request = source.StartActivity("POST api/images"))
        {
            db.FederatedActivities.Add(new Models.FederatedActivity { ActivityId = "a", Direction = Models.ActivityDirection.Outbound, DestinationInbox = "https://x.example/inbox" });
            db.FederatedActivities.Add(new Models.FederatedActivity { ActivityId = "b", Direction = Models.ActivityDirection.Inbound });
            db.FederatedActivities.Add(new Models.FederatedActivity { ActivityId = "c", Direction = Models.ActivityDirection.Outbound, TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" });
            await db.SaveChangesAsync();
            Assert.Equal(request!.Id, (await db.FederatedActivities.FindAsync(db.FederatedActivities.Local.Single(x => x.ActivityId == "a").Id))!.TraceParent);
        }

        db.FederatedActivities.Add(new Models.FederatedActivity { ActivityId = "d", Direction = Models.ActivityDirection.Outbound });
        await db.SaveChangesAsync();

        var saved = db.FederatedActivities.ToDictionary(x => x.ActivityId, x => x.TraceParent);
        Assert.Null(saved["b"]);
        Assert.Equal("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", saved["c"]);
        Assert.Null(saved["d"]);
    }

    [Fact]
    public void DeliverySpan_ContinuesTheQueuingTrace_ThenLinksToItOnRetries()
    {
        using var listener = Listen();
        const string queuedIn = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

        using (var first = Services.FederationDeliveryService.StartSpan("federation deliver", new Models.FederatedActivity { TraceParent = queuedIn }))
        {
            Assert.Equal("0af7651916cd43dd8448eb211c80319c", first!.TraceId.ToString());
            Assert.Equal("b7ad6b7169203331", first.ParentSpanId.ToString());
            Assert.Equal(ActivityKind.Consumer, first.Kind);
        }

        using (var retry = Services.FederationDeliveryService.StartSpan("federation deliver", new Models.FederatedActivity { TraceParent = queuedIn, DeliveryAttempts = 2 }))
        {
            Assert.NotEqual("0af7651916cd43dd8448eb211c80319c", retry!.TraceId.ToString());
            Assert.Equal("0af7651916cd43dd8448eb211c80319c", Assert.Single(retry.Links).Context.TraceId.ToString());
        }

        using var untraced = Services.FederationDeliveryService.StartSpan("federation deliver", new Models.FederatedActivity { TraceParent = "garbage" });
        Assert.Equal(default, untraced!.ParentSpanId);
        Assert.Empty(untraced.Links);
    }

    [Fact]
    public void Browser_SaysWhetherToTrace()
    {
        var off = Relay(new TelemetryOptions { Otlp = { Endpoint = "http://collector:4318", Protocol = "http/protobuf" } }).Controller;
        Assert.False(Read(off.Browser()).GetProperty("enabled").GetBoolean());

        var grpcOnly = Relay(new TelemetryOptions { Otlp = { Endpoint = "http://collector:4317" }, Browser = { Enabled = true } }).Controller;
        Assert.False(Read(grpcOnly.Browser()).GetProperty("enabled").GetBoolean());

        var on = Relay(Enabled(browser => browser.SampleRatio = 4)).Controller;
        var config = Read(on.Browser());
        Assert.True(config.GetProperty("enabled").GetBoolean());
        Assert.Equal("studiofed-spa", config.GetProperty("serviceName").GetString());
        Assert.Equal(1, config.GetProperty("sampleRatio").GetDouble());
    }

    [Fact]
    public async Task Traces_GoOnToTheCollector_StampedAndWithItsHeaders()
    {
        var (controller, collector) = Relay(Enabled(browser => browser.Headers = "x-key=secret"));
        Post(controller, """{"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"studiofed-api"}}]}}]}""");

        var result = await controller.Traces(CancellationToken.None);

        Assert.Equal(200, Assert.IsType<StatusCodeResult>(result).StatusCode);
        var sent = Assert.Single(collector.Requests);
        Assert.Equal(new Uri("http://collector:4318/v1/traces"), sent.Uri);
        Assert.Equal("secret", sent.Headers["x-key"]);
        Assert.Equal("application/json", sent.ContentType);
        Assert.Contains("\"studiofed-spa\"", sent.Body);
        Assert.DoesNotContain("studiofed-api", sent.Body);
    }

    [Fact]
    public async Task Traces_AreRefused_WhenOffOrMalformed()
    {
        var (off, offCollector) = Relay(new TelemetryOptions { Otlp = { Endpoint = "http://collector:4318", Protocol = "http/protobuf" } });
        Post(off, """{"resourceSpans":[]}""");
        Assert.IsType<NotFoundResult>(await off.Traces(CancellationToken.None));

        var (wrongType, _) = Relay(Enabled());
        Post(wrongType, """{"resourceSpans":[]}""", "application/x-protobuf");
        Assert.Equal(415, Assert.IsType<StatusCodeResult>(await wrongType.Traces(CancellationToken.None)).StatusCode);

        var (bad, badCollector) = Relay(Enabled());
        Post(bad, """{"spans":[]}""");
        Assert.IsType<BadRequestResult>(await bad.Traces(CancellationToken.None));

        Assert.Empty(offCollector.Requests);
        Assert.Empty(badCollector.Requests);
    }

    [Fact]
    public async Task Traces_OverTheSizeLimit_AreRefused_EvenWithoutALength()
    {
        var big = $$"""{"resourceSpans":[],"pad":"{{new string('x', 2000)}}"}""";

        var (declared, collector) = Relay(Enabled(browser => browser.MaxBodyBytes = 1000));
        Post(declared, big);
        Assert.Equal(413, Assert.IsType<StatusCodeResult>(await declared.Traces(CancellationToken.None)).StatusCode);

        var (undeclared, _) = Relay(Enabled(browser => browser.MaxBodyBytes = 1000));
        Post(undeclared, big);
        undeclared.HttpContext.Request.ContentLength = null;
        Assert.Equal(413, Assert.IsType<StatusCodeResult>(await undeclared.Traces(CancellationToken.None)).StatusCode);

        Assert.Empty(collector.Requests);
    }

    [Fact]
    public async Task Traces_AnswerBadGateway_WhenTheCollectorFails()
    {
        var (refused, _) = Relay(Enabled(), HttpStatusCode.ServiceUnavailable);
        Post(refused, """{"resourceSpans":[]}""");
        Assert.Equal(502, Assert.IsType<StatusCodeResult>(await refused.Traces(CancellationToken.None)).StatusCode);

        var (down, _) = Relay(Enabled(), failWith: new HttpRequestException("connection refused"));
        Post(down, """{"resourceSpans":[]}""");
        Assert.Equal(502, Assert.IsType<StatusCodeResult>(await down.Traces(CancellationToken.None)).StatusCode);
    }

    private static TelemetryOptions Enabled(Action<BrowserTelemetryOptions>? configure = null)
    {
        var options = new TelemetryOptions { Otlp = { Endpoint = "http://collector:4318", Protocol = "http/protobuf" }, Browser = { Enabled = true } };
        configure?.Invoke(options.Browser);
        return options;
    }

    private static (TelemetryController Controller, Collector Collector) Relay(
        TelemetryOptions options, HttpStatusCode status = HttpStatusCode.OK, Exception? failWith = null)
    {
        var collector = new Collector(status, failWith);
        var controller = new TelemetryController(
            Microsoft.Extensions.Options.Options.Create(options), new Factory(collector), NullLogger<TelemetryController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (controller, collector);
    }

    private static void Post(ControllerBase controller, string body, string contentType = "application/json")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        controller.HttpContext.Request.Method = "POST";
        controller.HttpContext.Request.ContentType = contentType;
        controller.HttpContext.Request.ContentLength = bytes.Length;
        controller.HttpContext.Request.Body = new MemoryStream(bytes);
    }

    private static JsonElement Read(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);

    private sealed record Sent(Uri Uri, Dictionary<string, string> Headers, string? ContentType, string Body);

    private sealed class Collector(HttpStatusCode status, Exception? failWith) : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (failWith is not null)
            {
                throw failWith;
            }

            Requests.Add(new Sent(
                request.RequestUri!,
                request.Headers.ToDictionary(x => x.Key, x => string.Join(",", x.Value)),
                request.Content?.Headers.ContentType?.MediaType,
                await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
