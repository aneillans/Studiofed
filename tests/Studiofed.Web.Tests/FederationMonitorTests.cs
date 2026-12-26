using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Tests;

public sealed class FederationMonitorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Theory]
    [InlineData("pending", DeliveryState.Queued, null)]
    [InlineData("delivered", DeliveryState.Delivered, null)]
    [InlineData("cancelled", DeliveryState.Cancelled, null)]
    [InlineData("failed:503", DeliveryState.Retrying, "503")]
    [InlineData("dead_letter:Failed after 5 attempts, last: HTTP 410", DeliveryState.DeadLetter, "Failed after 5 attempts, last: HTTP 410")]
    public void DeliveryStates_ReadStatus(string status, DeliveryState state, string? detail)
    {
        Assert.Equal(state, DeliveryStates.Of(status));
        Assert.Equal(detail, DeliveryStates.Detail(status));
    }

    [Fact]
    public async Task Summary_CountsDeliveries_NotOutboxEntriesOrFinishedFanouts()
    {
        var db = NewDb();
        Add(db, "pending", inbox: null);                       // a post's outbox entry
        Add(db, "pending", type: "ProfileUpdateFanout", inbox: null);
        Add(db, "pending", created: Now.AddHours(-3));
        Add(db, "failed:503");
        Add(db, "dead_letter:gone");
        Add(db, "cancelled");
        Add(db, "delivered", delivered: Now.AddHours(-1));
        Add(db, "delivered", delivered: Now.AddDays(-3));
        Add(db, "delivered", type: "ProfileUpdateFanout", inbox: null, delivered: Now.AddHours(-1)); // sent nothing itself
        Add(db, "pending", direction: ActivityDirection.Inbound);
        db.DeliveryLogs.AddRange(Log("https://a.example/inbox", true, Now.AddHours(-1), 100), Log("https://a.example/inbox", false, Now.AddHours(-2), 300));
        await db.SaveChangesAsync();

        var summary = await new PostgresFederationMonitor(db).GetSummaryAsync(Now.AddDays(-1));

        Assert.Equal((2, 1, 1, 1), (summary.Queued, summary.Retrying, summary.DeadLetter, summary.Cancelled));
        Assert.Equal((1, 1), (summary.DeliveredSince, summary.InboundSince));
        Assert.Equal((2, 1, 200d), (summary.AttemptsSince, summary.SuccessesSince, summary.AverageResponseMs));
        Assert.Equal(Now.AddHours(-3), summary.OldestWaitingUtc);
    }

    [Fact]
    public async Task ListOutbound_FiltersByStateAndType_NewestFirst()
    {
        var db = NewDb();
        var older = Add(db, "failed:503", type: "Create", created: Now.AddMinutes(-5));
        var newer = Add(db, "failed:500", type: "Create", created: Now);
        Add(db, "failed:500", type: "Delete");
        Add(db, "pending", type: "Create");
        Add(db, "pending", inbox: null, type: "Create");
        await db.SaveChangesAsync();
        var monitor = new PostgresFederationMonitor(db);

        Assert.Equal([newer.Id, older.Id], (await monitor.ListOutboundAsync(DeliveryState.Retrying, "Create", 10)).Select(x => x.Id));
        Assert.Equal(4, (await monitor.ListOutboundAsync(null, null, 10)).Count);
    }

    [Fact]
    public async Task ListDestinations_GroupsByServer_WithWaitingAndLastError()
    {
        var db = NewDb();
        db.DeliveryLogs.AddRange(
            Log("https://a.example/users/x/inbox", true, Now.AddHours(-3)),
            Log("https://a.example/inbox", false, Now.AddHours(-2), error: "old error"),
            Log("https://a.example/inbox", false, Now.AddHours(-1), error: "newest error"),
            Log("https://b.example/inbox", true, Now.AddHours(-1)),
            Log("https://c.example/inbox", false, Now.AddDays(-30)));
        Add(db, "failed:500", inbox: "https://a.example/inbox");
        Add(db, "pending", inbox: "https://d.example/inbox");
        Add(db, "delivered", inbox: "https://b.example/inbox");
        await db.SaveChangesAsync();

        var hosts = await new PostgresFederationMonitor(db).ListDestinationsAsync(Now.AddDays(-7));

        Assert.Equal(["a.example", "d.example", "b.example"], hosts.Select(x => x.Host));
        var a = hosts[0];
        Assert.Equal((3, 1, 1, "newest error"), (a.Attempts, a.Successes, a.Waiting, a.LastError));
        Assert.Equal(Now.AddHours(-3), a.LastSuccessUtc);
        Assert.Equal(Now.AddHours(-1), a.LastFailureUtc);
        Assert.Equal((0, 1), (hosts[1].Attempts, hosts[1].Waiting));
    }

    [Theory]
    [InlineData("failed:503", true, "failed:503", 3)]
    [InlineData("dead_letter:gone", true, "pending", 0)]
    [InlineData("cancelled:admin", true, "pending", 0)]
    // What it was about has changed or gone.
    [InlineData("cancelled", false, "cancelled", 3)]
    [InlineData("delivered", false, "delivered", 3)]
    [InlineData("pending", false, "pending", 3)]
    public async Task RetryNow_SendsRetryingNow_AndRequeuesStoppedDeliveries(string status, bool changed, string expectedStatus, int expectedAttempts)
    {
        var db = NewDb();
        var row = Add(db, status, attempts: 3, nextRetry: Now.AddHours(6));
        await db.SaveChangesAsync();

        Assert.Equal(changed, await new PostgresFederationMonitor(db).RetryNowAsync(row.Id) is null);

        db.ChangeTracker.Clear();
        var stored = await db.FederatedActivities.SingleAsync();
        Assert.Equal((expectedStatus, expectedAttempts), (stored.DeliveryStatus, stored.DeliveryAttempts));
        if (changed)
        {
            Assert.True(stored.NextRetryUtc <= DateTimeOffset.UtcNow);
        }
    }

    [Theory]
    [InlineData("pending", true)]
    [InlineData("failed:503", true)]
    [InlineData("dead_letter:gone", true)]
    [InlineData("delivered", false)]
    [InlineData("cancelled", false)]
    [InlineData("cancelled:admin", false)]
    public async Task Cancel_StopsUndeliveredDeliveries(string status, bool changed)
    {
        var db = NewDb();
        var row = Add(db, status, nextRetry: Now);
        await db.SaveChangesAsync();

        Assert.Equal(changed, await new PostgresFederationMonitor(db).CancelAsync(row.Id));

        db.ChangeTracker.Clear();
        var stored = await db.FederatedActivities.SingleAsync();
        Assert.Equal(changed ? "cancelled:admin" : status, stored.DeliveryStatus);
    }

    [Fact]
    public async Task Cancel_IgnoresOutboxEntries()
    {
        var db = NewDb();
        var outbox = Add(db, "pending", inbox: null);
        await db.SaveChangesAsync();

        Assert.False(await new PostgresFederationMonitor(db).CancelAsync(outbox.Id));
    }

    // ---- controller ----

    [Fact]
    public async Task Endpoints_RequireAdmin()
    {
        var controller = Controller(NewDb(), authorized: false);

        Assert.IsType<UnauthorizedResult>(await controller.Summary());
        Assert.IsType<UnauthorizedResult>(await controller.Outbound());
        Assert.IsType<UnauthorizedResult>(await controller.Inbound());
        Assert.IsType<UnauthorizedResult>(await controller.Destinations());
        Assert.IsType<UnauthorizedResult>(await controller.Activity(Guid.NewGuid()));
        Assert.IsType<UnauthorizedResult>(await controller.Retry(Guid.NewGuid()));
        Assert.IsType<UnauthorizedResult>(await controller.Cancel(Guid.NewGuid()));
    }

    [Fact]
    public async Task Outbound_RejectsUnknownState()
    {
        Assert.IsType<BadRequestObjectResult>(await Controller(NewDb()).Outbound(state: "lost"));
    }

    [Fact]
    public async Task Summary_ReportsWorkerStatus_AndNoRateWithoutAttempts()
    {
        var status = new FederationWorkerStatus();
        status.RecordRun(3);
        status.RecordError(new HttpRequestException("boom"));

        var json = Json(Assert.IsType<OkObjectResult>(await Controller(NewDb(), status: status).Summary()).Value);

        Assert.Equal(JsonValueKind.Null, json.GetProperty("successRate").ValueKind);
        Assert.Equal(3, json.GetProperty("worker").GetProperty("LastRunDelivered").GetInt32());
        Assert.Equal("HttpRequestException: boom", json.GetProperty("worker").GetProperty("LastError").GetString());
    }

    [Fact]
    public async Task Activity_ReturnsPayload_StateAndAttempts()
    {
        var db = NewDb();
        var row = Add(db, "failed:503", inbox: "https://a.example/inbox", payload: "{\"type\":\"Create\",\"actor\":\"https://here.example/users/alice\"}");
        db.DeliveryLogs.Add(new DeliveryLog { FederatedActivityId = row.Id, AttemptNumber = 1, HttpStatusCode = 503, DestinationInbox = "https://a.example/inbox" });
        await db.SaveChangesAsync();

        var json = Json(Assert.IsType<OkObjectResult>(await Controller(db).Activity(row.Id)).Value);

        Assert.Equal("Retrying", json.GetProperty("activity").GetProperty("state").GetString());
        Assert.Equal("503", json.GetProperty("activity").GetProperty("detail").GetString());
        Assert.Equal("a.example", json.GetProperty("activity").GetProperty("destinationHost").GetString());
        Assert.Equal("https://here.example/users/alice", json.GetProperty("actor").GetString());
        Assert.Equal(503, json.GetProperty("attempts")[0].GetProperty("HttpStatusCode").GetInt32());
    }

    [Fact]
    public async Task Inbound_ShowsActor_EvenForMalformedPayloads()
    {
        var db = NewDb();
        Add(db, "pending", direction: ActivityDirection.Inbound, payload: "{\"type\":\"Like\",\"actor\":\"https://remote.example/users/bob\"}");
        Add(db, "pending", direction: ActivityDirection.Inbound, payload: "not json");
        await db.SaveChangesAsync();

        var json = Json(Assert.IsType<OkObjectResult>(await Controller(db).Inbound()).Value);

        Assert.Equal([null, "https://remote.example/users/bob"], json.EnumerateArray().Select(x => x.GetProperty("actor").GetString()).Order());
    }

    [Fact]
    public async Task RetryAndCancel_Return404_ForMissingOrInbound_And409_WhenNotEligible()
    {
        var db = NewDb();
        var inbound = Add(db, "pending", direction: ActivityDirection.Inbound);
        var delivered = Add(db, "delivered");
        var failed = Add(db, "failed:500");
        await db.SaveChangesAsync();
        var controller = Controller(db);

        Assert.IsType<NotFoundResult>(await controller.Retry(Guid.NewGuid()));
        Assert.IsType<NotFoundResult>(await controller.Cancel(inbound.Id));
        Assert.IsType<ConflictObjectResult>(await controller.Retry(delivered.Id));
        Assert.IsType<NoContentResult>(await controller.Cancel(failed.Id));
    }

    private static OpsFederationController Controller(AppDbContext db, bool authorized = true, FederationWorkerStatus? status = null)
        => new(new FixedOpsAuth(authorized), new PostgresFederationMonitor(db), status ?? new FederationWorkerStatus())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static FederatedActivity Add(
        AppDbContext db,
        string status,
        string? inbox = "https://remote.example/inbox",
        string type = "Create",
        ActivityDirection direction = ActivityDirection.Outbound,
        DateTimeOffset? created = null,
        DateTimeOffset? delivered = null,
        int attempts = 0,
        DateTimeOffset? nextRetry = null,
        string payload = "{}")
    {
        var row = new FederatedActivity
        {
            ActivityId = Guid.NewGuid().ToString(),
            Username = "alice",
            Type = type,
            PayloadJson = payload,
            Direction = direction,
            DestinationInbox = inbox,
            DeliveryStatus = status,
            DeliveryAttempts = attempts,
            NextRetryUtc = nextRetry,
            CreatedUtc = created ?? Now,
            DeliveredUtc = delivered
        };
        db.FederatedActivities.Add(row);
        return row;
    }

    private static DeliveryLog Log(string inbox, bool success, DateTimeOffset at, long? ms = null, string? error = null)
        => new() { DestinationInbox = inbox, Success = success, AttemptedUtc = at, ResponseTimeMs = ms, ErrorMessage = error, FederatedActivityId = Guid.NewGuid() };

    private sealed class FixedOpsAuth(bool authorized) : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(authorized);
        public Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(authorized);
    }
}
