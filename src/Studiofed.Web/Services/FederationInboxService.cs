using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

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
        try
        {
            await ApplyAsync(username, payloadJson, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsDuplicate())
        {
            // The same activity, or another Follow by the same account, was saved at the same moment by another request.
            activityRepository.Discard();
            await ApplyAsync(username, payloadJson, cancellationToken);
        }
    }

    // An activity is recorded once, in the save that applies it. It can arrive again, sent once more or for someone else
    // it names, and is applied again as on Mastodon: some servers use one id each time an account follows another.
    private async Task ApplyAsync(string username, string payloadJson, CancellationToken cancellationToken)
    {
        var user = await userRepository.FindByUsernameAsync(username, cancellationToken)
            ?? throw new InvalidOperationException($"Unknown local user '{username}'.");

        using var document = JsonDocument.Parse(payloadJson);
        var root = document.RootElement;

        var type = InboundChecks.Text(root, "type") ?? "Unknown";
        var actor = InboundChecks.IdOf(root, "actor") ?? string.Empty;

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

        // Only an id on the actor's own server is theirs to use.
        var givenId = InboundChecks.Text(root, "id") is { Length: <= 2048 } id && !id.Contains('\0') && InboundChecks.SameOrigin(id, actor) ? id : null;
        var recorded = givenId is not null && await activityRepository.HasInboundAsync(givenId, cancellationToken);

        // Shared inboxes pass an activity to everyone it names. A Follow, or the Undo of one, is about one of them.
        var isUndo = string.Equals(type, "Undo", StringComparison.OrdinalIgnoreCase);
        JsonElement? follow = string.Equals(type, "Follow", StringComparison.OrdinalIgnoreCase) ? root
            : isUndo && root.TryGetProperty("object", out var undone) && string.Equals(InboundChecks.Text(undone, "type"), "Follow", StringComparison.OrdinalIgnoreCase) ? undone
            : null;
        if (follow is { } about
            && urls.LocalUsernameOf(InboundChecks.IdOf(about, "object"), httpContextAccessor.HttpContext?.Request) is { } followed
            && !string.Equals(followed, username, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (follow is not null && !isUndo)
        {
            await FollowAsync(user, actor, root, domainBlock, Record, cancellationToken);
            return;
        }

        Record();
        if (isUndo)
        {
            if (follow is not null)
            {
                await followRequestRepository.RemoveByRemoteActorAsync(user.Id, actor, cancellationToken: cancellationToken);
            }

            await activityRepository.SaveAsync(cancellationToken);
            return;
        }

        if (string.Equals(type, "Flag", StringComparison.OrdinalIgnoreCase))
        {
            // One report for each Flag.
            if (recorded || domainBlock?.RejectReports == true)
            {
                await activityRepository.SaveAsync(cancellationToken);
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

        // Their server answering a Follow one of our users sent. One that arrives again is about the Follow it names, not
        // about one sent since.
        if (type is "Accept" or "Reject" && FollowIdOf(root, out var answeredFollowId))
        {
            await follows.ApplyResponseAsync(user.Id, actor, answeredFollowId, accepted: type == "Accept", onlyNamed: recorded, cancellationToken);
        }

        await activityRepository.SaveAsync(cancellationToken);

        void Record()
        {
            if (!recorded)
            {
                activityRepository.QueueInbound(new FederatedActivity
                {
                    ActivityId = givenId ?? $"inbound:{Guid.NewGuid():N}",
                    Username = username,
                    Type = type,
                    PayloadJson = payloadJson,
                    Direction = ActivityDirection.Inbound
                });
            }
        }
    }

    private async Task FollowAsync(LocalUser user, string actor, JsonElement root, BlockedDomain? domainBlock, Action record, CancellationToken cancellationToken)
    {
        // Accepts and posts go to the inbox their actor document names (fetched and stored when their
        // signature was checked). Someone whose actor can't be fetched can't be answered, so isn't stored.
        var follower = await remoteActors.GetAsync(actor, refresh: false, cancellationToken);
        if (string.IsNullOrWhiteSpace(follower?.Inbox))
        {
            return;
        }

        record();
        var request = httpContextAccessor.HttpContext?.Request;
        await followRequestRepository.UpsertPendingAsync(new FollowRequest
        {
            LocalUserId = user.Id,
            RemoteActorId = actor,
            RemoteInbox = follower.Inbox,
            ActivityId = InboundChecks.Text(root, "id") ?? $"follow:{Guid.NewGuid():N}",
            // As on Mastodon, a follow from a limited server needs approval even where follows are approved automatically.
            Approved = user.AutoApproveFollows && domainBlock?.Severity != DomainBlockSeverity.Silence
        }, (stored, changed) =>
            // Approved now, or already a follower: answer this Follow (again, if they followed again). Otherwise it waits
            // for an answer, and an earlier one that hasn't gone out would be taken for it.
            !stored.Approved ? activityRepository.CancelWaitingAsync(stored.ObjectKey(), cancellationToken: cancellationToken)
                : request is not null ? FollowAnswers.QueueAsync(activityPubService, activityRepository, request, stored, user, accept: true, changed, cancellationToken)
                : Task.CompletedTask, cancellationToken);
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

        if (string.Equals(InboundChecks.Text(obj, "type"), "Follow", StringComparison.OrdinalIgnoreCase))
        {
            followId = InboundChecks.Text(obj, "id");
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

