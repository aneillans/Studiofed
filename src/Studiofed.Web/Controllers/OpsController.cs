using System.Text.Json;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Controllers;

[ApiController]
[Route("api/ops")]
public sealed class OpsController(
    IOpsAuthService adminAuthService,
    IUserRepository userRepository,
    IFollowRequestRepository followRequestRepository,
    IBlockedDomainRepository blockedDomainRepository,
    IBlockedUserRepository blockedUserRepository,
    IModerationRepository moderationRepository,
    IRelayService relayService,
    IRelayParticipationStore relayParticipationStore,
    IActivityPubService activityPubService,
    IActivityRepository activityRepository,
    IDeliveryRepository deliveryRepository,
    IAuthService authService,
    IRelayFollows? relayFollows = null) : ControllerBase
{
    [HttpPost("users")]
    public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest requestBody, CancellationToken cancellationToken)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(requestBody.Username))
        {
            return ValidationProblem("username is required.");
        }

        if (UsernameRules.Validate(requestBody.Username.Trim()) is { } usernameError)
        {
            return ValidationProblem(usernameError);
        }

        var existing = await userRepository.FindIncludingInactiveAsync(requestBody.Username, cancellationToken);
        if (existing is not null)
        {
            return Conflict(new { message = "Username already exists." });
        }

        var user = await userRepository.CreateAsync(new LocalUser
        {
            Username = requestBody.Username.Trim(),
            DisplayName = requestBody.DisplayName.Trim(),
            Summary = requestBody.Summary.Trim(),
            Email = string.IsNullOrWhiteSpace(requestBody.Email) ? null : requestBody.Email.Trim().ToLowerInvariant(),
            AutoApproveFollows = requestBody.AutoApproveFollows,
            Role = requestBody.Role ?? (requestBody.IsAdmin ? UserRole.Admin : UserRole.User)
        }, cancellationToken);

        if (!string.IsNullOrWhiteSpace(requestBody.Password))
        {
            var passwordSet = await authService.SetPasswordAsync(user.Id, requestBody.Password, cancellationToken);
            if (!passwordSet)
            {
                return ValidationProblem("Password does not meet the minimum length requirement.");
            }
        }

        return Created($"/users/{user.Username}", new { user.Id, user.Username });
    }

    [HttpGet("users")]
    public async Task<IActionResult> ListUsers([FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsStaffAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var rows = await userRepository.ListAsync(Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(rows.Select(x => new
        {
            x.Id,
            x.Username,
            x.DisplayName,
            x.AutoApproveFollows,
            IsAdmin = x.Role == UserRole.Admin,
            x.Role,
            x.CreatedUtc,
            x.SuspendedUtc,
            x.DeletedUtc,
            State = x.DeletedUtc is not null ? "deleted" : x.SuspendedUtc is not null ? "suspended" : "active"
        }));
    }

    [HttpGet("follows/pending")]
    public async Task<IActionResult> PendingFollows([FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var rows = await followRequestRepository.ListPendingAsync(Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(rows.Select(x => new
        {
            x.Id,
            username = x.LocalUser?.Username,
            x.RemoteActorId,
            x.RemoteInbox,
            x.ActivityId,
            x.CreatedUtc
        }));
    }

    [HttpPost("follows/{id:guid}/approve")]
    public async Task<IActionResult> ApproveFollow(Guid id, CancellationToken cancellationToken)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var request = await followRequestRepository.ApproveAsync(id, cancellationToken);
        if (request?.LocalUser is null)
        {
            return NotFound();
        }

        // Local followers aren't sent anything.
        if (request.FollowerUserId is null)
        {
            var acceptPayload = activityPubService.BuildAcceptFollowActivity(Request, request.LocalUser, request.RemoteActorId, request.ActivityId);
            await activityRepository.AddOutboundOnceAsync(new FederatedActivity
            {
                ActivityId = request.ResponseActivityId("accept"),
                Username = request.LocalUser.Username,
                Type = "Accept",
                PayloadJson = JsonSerializer.Serialize(acceptPayload),
                Direction = ActivityDirection.Outbound,
                DestinationInbox = request.RemoteInbox
            }, cancellationToken);
        }

        return Accepted(new { request.Id, status = "approved" });
    }

    [HttpPost("follows/{id:guid}/reject")]
    public async Task<IActionResult> RejectFollow(Guid id, [FromBody] RejectFollowRequest requestBody, CancellationToken cancellationToken)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var request = await followRequestRepository.RejectAsync(id, requestBody.Reason, cancellationToken);
        if (request?.LocalUser is null)
        {
            return NotFound();
        }

        // Local followers aren't sent anything.
        if (request.FollowerUserId is null)
        {
            var rejectPayload = activityPubService.BuildRejectFollowActivity(Request, request.LocalUser, request.RemoteActorId, request.ActivityId);
            await activityRepository.AddOutboundOnceAsync(new FederatedActivity
            {
                ActivityId = request.ResponseActivityId("reject"),
                Username = request.LocalUser.Username,
                Type = "Reject",
                PayloadJson = JsonSerializer.Serialize(rejectPayload),
                Direction = ActivityDirection.Outbound,
                DestinationInbox = request.RemoteInbox
            }, cancellationToken);
        }

        return Accepted(new { request.Id, status = "rejected", request.RejectionReason });
    }

    [HttpPost("follows/{id:guid}/undo")]
    public async Task<IActionResult> UndoFollow(Guid id, CancellationToken cancellationToken)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var request = await followRequestRepository.FindByIdAsync(id, cancellationToken);

        if (request?.LocalUser is null || !request.Approved)
        {
            return NotFound();
        }

        await followRequestRepository.RemoveByRemoteActorAsync(request.LocalUserId, request.RemoteActorId, cancellationToken);
        if (request.FollowerUserId is not null)
        {
            return Accepted(new { id, status = "undone" });
        }

        var undoPayload = activityPubService.BuildUndoActivity(Request, request.LocalUser.Username, new
        {
            id = $"accept:{request.Id}",
            type = "Accept"
        });

        await activityRepository.AddOutboundOnceAsync(new FederatedActivity
        {
            ActivityId = request.ResponseActivityId("undo"),
            Username = request.LocalUser.Username,
            Type = "Undo",
            PayloadJson = JsonSerializer.Serialize(undoPayload),
            Direction = ActivityDirection.Outbound,
            DestinationInbox = request.RemoteInbox
        }, cancellationToken);

        return Accepted(new { id, status = "undone" });
    }

    [HttpPost("moderation/blocked-domains")]
    public async Task<IActionResult> BlockDomain([FromBody] BlockDomainRequest requestBody, CancellationToken cancellationToken)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(requestBody.Domain))
        {
            return ValidationProblem("domain is required.");
        }

        var row = await blockedDomainRepository.AddAsync(requestBody.Domain, requestBody.Reason, requestBody.Mode, cancellationToken);
        return Ok(new { row.Id, row.Domain, row.Reason, row.Mode, row.CreatedUtc });
    }

    [HttpGet("moderation/blocked-domains")]
    public async Task<IActionResult> ListBlockedDomains([FromQuery] int limit = 200, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var rows = await blockedDomainRepository.ListAsync(Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(rows.Select(x => new { x.Id, x.Domain, x.Reason, x.Mode, x.CreatedUtc }));
    }

    [HttpPost("moderation/blocked-users")]
    public async Task<IActionResult> BlockUser([FromBody] BlockUserRequest requestBody, CancellationToken cancellationToken)
    {
        if (!await adminAuthService.IsStaffAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(requestBody.RemoteActorId))
        {
            return ValidationProblem("remoteActorId is required.");
        }

        var row = await blockedUserRepository.AddAsync(requestBody.RemoteActorId, requestBody.Reason, requestBody.ShadowSilence, cancellationToken);
        return Ok(new { row.Id, row.RemoteActorId, row.Reason, row.ShadowSilence, row.CreatedUtc });
    }

    [HttpGet("moderation/blocked-users")]
    public async Task<IActionResult> ListBlockedUsers([FromQuery] int limit = 200, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsStaffAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var rows = await blockedUserRepository.ListAsync(Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(rows.Select(x => new { x.Id, x.RemoteActorId, x.Reason, x.ShadowSilence, x.CreatedUtc }));
    }

    [HttpPost("moderation/reports")]
    public async Task<IActionResult> CreateModerationReport([FromBody] ModerationReportRequest requestBody, CancellationToken cancellationToken)
    {
        if (!await adminAuthService.IsStaffAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(requestBody.ReporterUsername) || string.IsNullOrWhiteSpace(requestBody.Reason))
        {
            return ValidationProblem("reporterUsername and reason are required.");
        }

        var row = await moderationRepository.AddReportAsync(new ModerationReport
        {
            ReporterUsername = requestBody.ReporterUsername.Trim(),
            TargetActorId = string.IsNullOrWhiteSpace(requestBody.TargetActorId) ? null : requestBody.TargetActorId.Trim(),
            TargetPostId = requestBody.TargetPostId,
            Reason = requestBody.Reason.Trim()
        }, cancellationToken);

        return Ok(new { row.Id, row.ReporterUsername, row.TargetActorId, row.TargetPostId, row.Reason, row.Status, row.CreatedUtc });
    }

    [HttpGet("moderation/reports")]
    public async Task<IActionResult> ListModerationReports([FromQuery] string? status = null, [FromQuery] int limit = 200, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsStaffAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var rows = await moderationRepository.ListReportsAsync(status, Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(rows.Select(x => new { x.Id, x.ReporterUsername, x.TargetActorId, x.TargetPostId, x.Reason, x.Status, x.CreatedUtc, x.ResolvedUtc }));
    }

    [HttpPost("moderation/reports/{id:guid}/resolve")]
    public async Task<IActionResult> ResolveModerationReport(Guid id, CancellationToken cancellationToken)
    {
        if (!await adminAuthService.IsStaffAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var row = await moderationRepository.ResolveReportAsync(id, cancellationToken);
        if (row is null)
        {
            return NotFound();
        }

        return Ok(new { row.Id, row.Status, row.ResolvedUtc });
    }

    [HttpGet("federation/activities")]
    public async Task<IActionResult> RecentFederationActivities([FromQuery] int limit = 200, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var rows = await activityRepository.ListRecentAsync(Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(rows.Select(x => new
        {
            x.Id,
            x.ActivityId,
            x.Username,
            x.Type,
            x.Direction,
            x.DestinationInbox,
            x.DeliveryStatus,
            x.DeliveryAttempts,
            x.CreatedUtc,
            x.DeliveredUtc
        }));
    }

    [HttpGet("federation/dead-letter")]
    public async Task<IActionResult> DeadLetterActivities([FromQuery] int limit = 200, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var rows = await activityRepository.ListRecentAsync(Math.Clamp(limit, 1, 500), cancellationToken);
        var deadLetters = rows
            .Where(x => x.Direction == ActivityDirection.Outbound && x.DeliveryStatus.StartsWith("dead_letter:", StringComparison.OrdinalIgnoreCase))
            .Select(x => new
            {
                x.Id,
                x.ActivityId,
                x.Username,
                x.Type,
                x.DestinationInbox,
                x.DeliveryStatus,
                x.DeliveryAttempts,
                x.CreatedUtc
            });

        return Ok(deadLetters);
    }

    [HttpGet("federation/delivery-metrics")]
    public async Task<IActionResult> DeliveryMetrics([FromQuery] string? inbox = null, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var (totalAttempts, successCount, avgResponseTimeMs) = await deliveryRepository.GetDeliveryMetricsAsync(inbox, cancellationToken);
        var successRate = totalAttempts == 0 ? 0 : (double)successCount / totalAttempts;

        return Ok(new
        {
            inbox,
            totalAttempts,
            successCount,
            failedCount = totalAttempts - successCount,
            successRate,
            averageResponseTimeMs = Math.Round(avgResponseTimeMs, 2)
        });
    }

    [HttpGet("federation/delivery-failures")]
    public async Task<IActionResult> RecentDeliveryFailures([FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var rows = await deliveryRepository.ListFailedDeliveriesAsync(Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(rows.Select(x => new
        {
            x.Id,
            x.FederatedActivityId,
            x.AttemptNumber,
            x.AttemptedUtc,
            x.DestinationInbox,
            x.HttpStatusCode,
            x.ErrorMessage,
            x.ResponseTimeMs
        }));
    }

    [HttpGet("federation/queue")]
    public async Task<IActionResult> FederationQueue([FromQuery] int limit = 500, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var rows = await activityRepository.ListRecentAsync(Math.Clamp(limit, 1, 2_000), cancellationToken);
        // Outbox entries (outbound, no destination) are never delivered, so they aren't part of the queue.
        var outbound = rows
            .Where(x => x.Direction == ActivityDirection.Outbound && (x.DestinationInbox != null || x.Type == "ProfileUpdateFanout"))
            .ToList();
        var fanoutJobs = outbound
            .Where(x => x.Type == "ProfileUpdateFanout")
            .Select(x => new
            {
                x.Id,
                x.ActivityId,
                x.Username,
                x.DeliveryStatus,
                x.DeliveryAttempts,
                x.CreatedUtc,
                x.NextRetryUtc,
                x.DeliveredUtc
            })
            .Take(200)
            .ToList();

        return Ok(new
        {
            sampleSize = outbound.Count,
            pending = outbound.Count(x => x.DeliveryStatus == "pending"),
            failed = outbound.Count(x => x.DeliveryStatus.StartsWith("failed:")),
            deadLetter = outbound.Count(x => x.DeliveryStatus.StartsWith("dead_letter:")),
            delivered = outbound.Count(x => x.DeliveryStatus == "delivered"),
            profileUpdateFanout = new
            {
                pending = fanoutJobs.Count(x => x.DeliveryStatus == "pending"),
                failed = fanoutJobs.Count(x => x.DeliveryStatus.StartsWith("failed:")),
                deadLetter = fanoutJobs.Count(x => x.DeliveryStatus.StartsWith("dead_letter:")),
                delivered = fanoutJobs.Count(x => x.DeliveryStatus == "delivered"),
                jobs = fanoutJobs
            }
        });
    }

    [HttpPost("federation/queue/{id:guid}/requeue")]
    public async Task<IActionResult> RequeueFederationJob(Guid id, [FromBody] RequeueFederationJobRequest requestBody, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var job = await activityRepository.FindByIdAsync(id, cancellationToken);
        if (job is null || job.Direction != ActivityDirection.Outbound)
        {
            return NotFound();
        }

        if (!job.DeliveryStatus.StartsWith("dead_letter:", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { message = "Only dead-letter jobs can be requeued." });
        }

        if (requestBody.OnlyProfileUpdateFanout && !string.Equals(job.Type, "ProfileUpdateFanout", StringComparison.Ordinal))
        {
            return BadRequest(new { message = "Only ProfileUpdateFanout jobs can be requeued with current settings." });
        }

        var ok = await activityRepository.RequeueDeadLetterAsync(id, requestBody.ResetAttempts, cancellationToken);
        if (!ok)
        {
            return Conflict(new { message = "Job is no longer eligible for requeue." });
        }

        return Accepted(new { id, status = "requeued", resetAttempts = requestBody.ResetAttempts });
    }

    [HttpGet("federation/relay")]
    public async Task<IActionResult> RelayStatus([FromQuery] int limit = 200, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        var subscriptions = relayFollows is null
            ? await relayService.ListSubscriptionsAsync(Math.Clamp(limit, 1, 500), cancellationToken)
            : await relayFollows.ListAsync(Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(new
        {
            enabled = await relayParticipationStore.IsEnabledAsync(cancellationToken),
            subscriptions = subscriptions.Select(x => new
            {
                x.Id,
                // Until a relay we followed accepts, its actor isn't known.
                relayActorId = x.Approved || x.FollowActivityId is null ? x.RelayActorId : null,
                x.RelayInbox,
                x.CreatedUtc,
                state = x.Approved ? "active" : "pending",
                followedByUs = x.FollowActivityId is not null
            })
        });
    }

    /// <summary>Subscribes to a Mastodon-style relay by its inbox: sends it a Follow from the instance actor.</summary>
    [HttpPost("federation/relay/subscriptions")]
    public async Task<IActionResult> SubscribeToRelay([FromBody] RelaySubscribeRequest requestBody, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        if (relayFollows is null)
        {
            return NotFound();
        }

        try
        {
            var subscription = await relayFollows.SubscribeAsync(Request, requestBody.Inbox ?? string.Empty, cancellationToken);
            return Accepted(new { subscription.Id, subscription.RelayInbox, state = subscription.Approved ? "active" : "pending" });
        }
        catch (ArgumentException ex)
        {
            return ValidationProblem(ex.Message);
        }
    }

    /// <summary>Ends a relay subscription, sending an Undo of our Follow when we subscribed to it.</summary>
    [HttpDelete("federation/relay/subscriptions/{id:guid}")]
    public async Task<IActionResult> UnsubscribeFromRelay(Guid id, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        return relayFollows is not null && await relayFollows.UnsubscribeAsync(Request, id, cancellationToken) ? NoContent() : NotFound();
    }

    [HttpPost("federation/relay/participation")]
    public async Task<IActionResult> SetRelayParticipation([FromBody] RelayParticipationRequest requestBody, CancellationToken cancellationToken = default)
    {
        if (!await adminAuthService.IsAuthorizedAsync(Request, cancellationToken))
        {
            return Unauthorized();
        }

        await relayParticipationStore.SetEnabledAsync(requestBody.Enabled, cancellationToken);
        return Ok(new { enabled = await relayParticipationStore.IsEnabledAsync(cancellationToken) });
    }
}

/// <summary>A new account. <see cref="Role"/> wins over the older <see cref="IsAdmin"/> flag when both are given.</summary>
public sealed record CreateUserRequest(string Username, string DisplayName, string Summary, bool IsAdmin, bool AutoApproveFollows = true, string? Email = null, string? Password = null, UserRole? Role = null);
public sealed record BlockDomainRequest(string Domain, string Reason, DomainBlockMode Mode = DomainBlockMode.BlockAll);
public sealed record BlockUserRequest(string RemoteActorId, string Reason, bool ShadowSilence = false);
public sealed record ModerationReportRequest(string ReporterUsername, string? TargetActorId, Guid? TargetPostId, string Reason);
public sealed record RejectFollowRequest(string? Reason);
public sealed record RelayParticipationRequest(bool Enabled);
public sealed record RelaySubscribeRequest(string? Inbox);
public sealed record RequeueFederationJobRequest(bool ResetAttempts = false, bool OnlyProfileUpdateFanout = true);

