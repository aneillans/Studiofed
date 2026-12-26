using System.Text.Json;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Controllers;

/// <summary>Federation queue monitoring for administrators: what's waiting, what failed, what arrived.</summary>
[ApiController]
[Route("api/ops/federation")]
public sealed class OpsFederationController(
    IOpsAuthService opsAuthService,
    IFederationMonitor monitor,
    FederationWorkerStatus workerStatus) : ControllerBase
{
    [HttpGet("summary")]
    public async Task<IActionResult> Summary([FromQuery] int hours = 24, CancellationToken cancellationToken = default)
    {
        if (!await opsAuthService.IsStaffAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        hours = Math.Clamp(hours, 1, 24 * 30);
        var summary = await monitor.GetSummaryAsync(DateTimeOffset.UtcNow.AddHours(-hours), cancellationToken);
        var worker = workerStatus.Snapshot();
        return Ok(new
        {
            windowHours = hours,
            summary.Queued,
            summary.Retrying,
            summary.DeadLetter,
            summary.Cancelled,
            summary.DeliveredSince,
            summary.InboundSince,
            summary.OldestWaitingUtc,
            summary.AttemptsSince,
            summary.SuccessesSince,
            successRate = summary.AttemptsSince == 0 ? (double?)null : (double)summary.SuccessesSince / summary.AttemptsSince,
            averageResponseMs = Math.Round(summary.AverageResponseMs),
            worker = new { worker.LastRunUtc, worker.LastRunDelivered, worker.LastErrorUtc, worker.LastError }
        });
    }

    [HttpGet("outbound")]
    public async Task<IActionResult> Outbound([FromQuery] string? state = null, [FromQuery] string? type = null, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        if (!await opsAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (!DeliveryStates.TryParse(state, out var parsed))
        {
            return BadRequest(new { message = "state must be one of: all, queued, retrying, deadletter, delivered, cancelled." });
        }

        var rows = await monitor.ListOutboundAsync(parsed, type, Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(rows.Select(Row));
    }

    [HttpGet("inbound")]
    public async Task<IActionResult> Inbound([FromQuery] string? type = null, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        if (!await opsAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var rows = await monitor.ListInboundAsync(type, Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(rows.Select(x => new
        {
            x.Id,
            x.ActivityId,
            x.Type,
            x.Username,
            actor = ReadActor(x.PayloadJson),
            x.CreatedUtc
        }));
    }

    [HttpGet("activities/{id:guid}")]
    public async Task<IActionResult> Activity(Guid id, CancellationToken cancellationToken = default)
    {
        if (!await opsAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var activity = await monitor.FindAsync(id, cancellationToken);
        if (activity is null)
        {
            return NotFound();
        }

        var attempts = await monitor.ListAttemptsAsync(id, cancellationToken);
        var stopped = activity.Direction == ActivityDirection.Outbound && DeliveryStates.Of(activity.DeliveryStatus) is DeliveryState.DeadLetter or DeliveryState.Cancelled;
        return Ok(new
        {
            activity = Row(activity),
            direction = activity.Direction.ToString(),
            actor = ReadActor(activity.PayloadJson),
            activity.PayloadJson,
            // Why a dead letter or cancelled delivery can't be requeued; null when it can.
            requeueRefusal = stopped ? await monitor.WhyNotRequeueAsync(activity, cancellationToken) : null,
            attempts = attempts.Select(x => new { x.AttemptNumber, x.AttemptedUtc, x.Success, x.HttpStatusCode, x.ResponseTimeMs, x.ErrorMessage })
        });
    }

    [HttpGet("destinations")]
    public async Task<IActionResult> Destinations([FromQuery] int days = 7, CancellationToken cancellationToken = default)
    {
        if (!await opsAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        days = Math.Clamp(days, 1, 90);
        return Ok(await monitor.ListDestinationsAsync(DateTimeOffset.UtcNow.AddDays(-days), cancellationToken));
    }

    [HttpPost("activities/{id:guid}/retry")]
    public Task<IActionResult> Retry(Guid id, CancellationToken cancellationToken = default)
        => ChangeAsync(id, monitor.RetryNowAsync, cancellationToken);

    [HttpPost("activities/{id:guid}/cancel")]
    public Task<IActionResult> Cancel(Guid id, CancellationToken cancellationToken = default)
        => ChangeAsync(id, async (x, ct) => await monitor.CancelAsync(x, ct) ? null : "Delivered or already cancelled deliveries can't be cancelled.", cancellationToken);

    // change gives why it can't be done, or null once it is.
    private async Task<IActionResult> ChangeAsync(Guid id, Func<Guid, CancellationToken, Task<string?>> change, CancellationToken cancellationToken)
    {
        if (!await opsAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var activity = await monitor.FindAsync(id, cancellationToken);
        if (activity is null || activity.Direction != ActivityDirection.Outbound)
        {
            return NotFound();
        }

        return await change(id, cancellationToken) is { } conflict ? Conflict(new { message = conflict }) : NoContent();
    }

    private static object Row(FederatedActivity x) => new
    {
        x.Id,
        x.ActivityId,
        x.Type,
        x.Username,
        x.DestinationInbox,
        destinationHost = x.DestinationInbox is null ? null : PostgresFederationMonitor.HostOf(x.DestinationInbox),
        state = DeliveryStates.Of(x.DeliveryStatus).ToString(),
        detail = DeliveryStates.Detail(x.DeliveryStatus),
        // Cancelled since what it's about was changed, taken back or deleted, so it can't be requeued.
        withdrawn = x.DeliveryStatus == DeliveryStates.Withdrawn,
        attempts = x.DeliveryAttempts,
        x.NextRetryUtc,
        x.CreatedUtc,
        x.DeliveredUtc
    };

    // The payload came from a remote server; anything unexpected just means no actor to show.
    private static string? ReadActor(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("actor", out var actor)
                && actor.ValueKind == JsonValueKind.String
                ? actor.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
