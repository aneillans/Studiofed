using System.Text.Json;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public sealed class FederationInboxService(
    IUserRepository userRepository,
    IFollowRequestRepository followRequestRepository,
    IBlockedDomainRepository blockedDomainRepository,
    IBlockedUserRepository blockedUserRepository,
    IModerationRepository moderationRepository,
    IEmailNotificationService emailNotificationService,
    IActivityRepository activityRepository,
    IActivityPubService activityPubService,
    IHttpContextAccessor httpContextAccessor,
    PublicUrls urls,
    IFollows follows,
    IRemoteActors remoteActors) : IFederationInboxService
{
    public async Task ProcessInboundAsync(string username, string payloadJson, CancellationToken cancellationToken = default)
    {
        var user = await userRepository.FindByUsernameAsync(username, cancellationToken)
            ?? throw new InvalidOperationException($"Unknown local user '{username}'.");

        using var document = JsonDocument.Parse(payloadJson);
        var root = document.RootElement;

        var type = root.TryGetProperty("type", out var typeElement)
            ? typeElement.GetString() ?? "Unknown"
            : "Unknown";

        var actor = root.TryGetProperty("actor", out var actorElement)
            ? actorElement.GetString() ?? string.Empty
            : string.Empty;

        var actorDomain = TryGetDomain(actor);
        if (!string.IsNullOrWhiteSpace(actor) && await blockedUserRepository.IsBlockedAsync(actor, cancellationToken))
        {
            var blockedUser = await blockedUserRepository.FindAsync(actor, cancellationToken);
            if (blockedUser?.ShadowSilence == true)
            {
                return;
            }

            return;
        }

        // A suspended server is refused outright; a limited (silenced) one's follows wait for approval, below.
        var domainBlock = string.IsNullOrWhiteSpace(actorDomain) ? null : await blockedDomainRepository.RuleForAsync(actorDomain, cancellationToken);
        if (domainBlock?.Severity == DomainBlockSeverity.Suspend)
        {
            return;
        }

        await activityRepository.AddInboundAsync(new FederatedActivity
        {
            ActivityId = root.TryGetProperty("id", out var idElement) ? idElement.GetString() ?? $"inbound:{Guid.NewGuid():N}" : $"inbound:{Guid.NewGuid():N}",
            Username = username,
            Type = type,
            PayloadJson = payloadJson,
            Direction = ActivityDirection.Inbound
        }, cancellationToken);

        if (string.Equals(type, "Undo", StringComparison.OrdinalIgnoreCase))
        {
            if (root.TryGetProperty("object", out var objectElement)
                && objectElement.ValueKind == JsonValueKind.Object
                && objectElement.TryGetProperty("type", out var undoType)
                && string.Equals(undoType.GetString(), "Follow", StringComparison.OrdinalIgnoreCase))
            {
                await followRequestRepository.RemoveByRemoteActorAsync(user.Id, actor, cancellationToken);
            }

            return;
        }

        if (string.Equals(type, "Flag", StringComparison.OrdinalIgnoreCase))
        {
            if (domainBlock?.RejectReports == true)
            {
                return;
            }

            var remoteTargetId = TryGetTargetId(root);
            var reason = TryGetFlagReason(root);
            var report = await moderationRepository.AddReportAsync(new ModerationReport
            {
                ReporterUsername = string.IsNullOrWhiteSpace(actor) ? "remote:unknown" : $"remote:{actor}",
                TargetActorId = remoteTargetId,
                TargetPostId = TryGetLocalPostId(remoteTargetId, httpContextAccessor.HttpContext?.Request),
                Reason = reason
            }, cancellationToken);

            await emailNotificationService.QueueRemoteModerationReportAsync(report, actor, remoteTargetId, cancellationToken);
            return;
        }

        // Their server answering a Follow one of our users sent.
        if (type is "Accept" or "Reject" && FollowIdOf(root, out var answeredFollowId))
        {
            await follows.ApplyResponseAsync(user.Id, actor, answeredFollowId, accepted: type == "Accept", cancellationToken);
            return;
        }

        if (!string.Equals(type, "Follow", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Accepts and posts go to the inbox their actor document names (fetched and stored when their
        // signature was checked). Someone whose actor can't be fetched can't be answered, so isn't stored.
        var follower = await remoteActors.GetAsync(actor, refresh: false, cancellationToken);
        if (string.IsNullOrWhiteSpace(follower?.Inbox))
        {
            return;
        }

        var inbox = follower.Inbox;
        var followRequest = await followRequestRepository.UpsertPendingAsync(new FollowRequest
        {
            LocalUserId = user.Id,
            RemoteActorId = actor,
            RemoteInbox = inbox,
            ActivityId = root.TryGetProperty("id", out var followId) ? followId.GetString() ?? $"follow:{Guid.NewGuid():N}" : $"follow:{Guid.NewGuid():N}",
            // As on Mastodon, a follow from a limited server needs approval even where follows are approved automatically.
            Approved = user.AutoApproveFollows && domainBlock?.Severity != DomainBlockSeverity.Silence
        }, cancellationToken);

        // Approved now, or already a follower: answer this Follow (again, if they followed again).
        if (!followRequest.Approved)
        {
            return;
        }

        var request = httpContextAccessor.HttpContext?.Request;
        if (request is null)
        {
            return;
        }

        var accept = activityPubService.BuildAcceptFollowActivity(request, user, followRequest.RemoteActorId, followRequest.ActivityId);
        await activityRepository.AddOutboundOnceAsync(new FederatedActivity
        {
            ActivityId = followRequest.ResponseActivityId("accept"),
            Username = user.Username,
            Type = "Accept",
            PayloadJson = JsonSerializer.Serialize(accept),
            Direction = ActivityDirection.Outbound,
            DestinationInbox = followRequest.RemoteInbox
        }, cancellationToken);
    }

    private static string? TryGetDomain(string actorId)
    {
        if (!Uri.TryCreate(actorId, UriKind.Absolute, out var uri))
        {
            return null;
        }

        return uri.Host.ToLowerInvariant();
    }

    // An Accept or Reject's object is the Follow: its id as a string, or the Follow itself.
    private static bool FollowIdOf(JsonElement root, out string? followId)
    {
        followId = null;
        if (!root.TryGetProperty("object", out var obj))
        {
            return false;
        }

        if (obj.ValueKind == JsonValueKind.String)
        {
            followId = obj.GetString();
            return true;
        }

        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty("type", out var objType)
            && string.Equals(objType.GetString(), "Follow", StringComparison.OrdinalIgnoreCase))
        {
            followId = obj.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
            return true;
        }

        return false;
    }

    private static string TryGetFlagReason(JsonElement root)
    {
        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
        {
            var text = content.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text.Trim();
            }
        }

        if (root.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String)
        {
            var text = summary.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text.Trim();
            }
        }

        return "Remote moderation report received via ActivityPub Flag.";
    }

    private static string? TryGetTargetId(JsonElement root)
    {
        if (!root.TryGetProperty("object", out var objectElement))
        {
            return null;
        }

        if (objectElement.ValueKind == JsonValueKind.String)
        {
            return objectElement.GetString();
        }

        if (objectElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in objectElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var id = item.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        return id;
                    }
                }
            }
        }

        if (objectElement.ValueKind == JsonValueKind.Object
            && objectElement.TryGetProperty("id", out var idElement)
            && idElement.ValueKind == JsonValueKind.String)
        {
            return idElement.GetString();
        }

        return null;
    }

    private Guid? TryGetLocalPostId(string? targetId, HttpRequest? request)
    {
        if (string.IsNullOrWhiteSpace(targetId)
            || !Uri.TryCreate(targetId, UriKind.Absolute, out var uri)
            || !urls.IsLocalHost(uri.Host, request))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 2
            && string.Equals(segments[0], "posts", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(segments[1], out var postId))
        {
            return postId;
        }

        return null;
    }
}

