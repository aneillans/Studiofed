using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

/// <summary>
/// Reports (Flag activities) from other servers. As on Mastodon, one is for whoever runs this server and not for the
/// account whose inbox it reached, and it becomes a report for each account it names, with those of the account's posts
/// and comments it names that the sender's server could have seen.
/// </summary>
public sealed class RemoteReports(AppDbContext db, PublicUrls urls, IEmailNotificationService email, ILogger<RemoteReports> logger)
{
    /// <summary>Mastodon's limit on a report's text.</summary>
    public const int MaxReasonLength = 5_000;

    private const int MaxNamed = 500;
    private const int MaxAccounts = 20;

    public static bool IsReport(JsonElement activity)
        => string.Equals(InboundChecks.Text(activity, "type"), "Flag", StringComparison.OrdinalIgnoreCase);

    /// <summary>Stores what <paramref name="activity"/> reports, once, and tells the staff. Does nothing with any other activity.</summary>
    public async Task HandleAsync(HttpRequest request, JsonElement activity, CancellationToken cancellationToken = default)
    {
        if (!IsReport(activity) || InboundChecks.IdOf(activity, "actor") is not { Length: > 0 } sender || sender.Contains('\0')
            || !Uri.TryCreate(sender, UriKind.Absolute, out var server))
        {
            return;
        }

        if (await InboundChecks.IsBlockedAsync(db, sender, cancellationToken)
            || (await DomainBlocks.RuleForAsync(db, sender, cancellationToken))?.RejectReports == true)
        {
            return;
        }

        // Only an id on the sender's own server is theirs to use.
        var id = InboundChecks.Text(activity, "id") is { Length: <= 2048 } given && !given.Contains('\0') && InboundChecks.SameOrigin(given, sender) ? given : null;
        if (id is not null && await db.FederatedActivities.AnyAsync(x => x.ActivityId == id && x.Direction == ActivityDirection.Inbound, cancellationToken))
        {
            return;
        }

        var reported = await ReportedAsync(request, server, NamedBy(activity), cancellationToken);
        if (reported.Count == 0)
        {
            logger.LogInformation("Ignored a report from {Sender}: it names nobody here", sender);
            return;
        }

        var reason = ReasonOf(activity);
        var reports = reported.Select(x => new ReportNotice(new ModerationReport
        {
            ReporterUsername = $"remote:{sender}",
            TargetActorId = x.Account,
            TargetPostIds = [.. x.Posts.Select(p => p.Id)],
            TargetCommentIds = [.. x.Comments.Select(c => c.Id)],
            Reason = reason
        }, LinksTo(request, x))).ToList();
        db.ModerationReports.AddRange(reports.Select(x => x.Report));
        db.FederatedActivities.Add(new FederatedActivity
        {
            ActivityId = id ?? $"inbound:{Guid.NewGuid():N}",
            Username = InstanceActor.ActivityUsername,
            Type = "Flag",
            PayloadJson = activity.GetRawText(),
            Direction = ActivityDirection.Inbound
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsDuplicate())
        {
            // It arrived twice at the same moment, and the other request stored it.
            db.ChangeTracker.Clear();
            return;
        }

        try
        {
            // The report won't be taken again, so this goes on even if its sender has gone.
            await email.QueueRemoteModerationReportAsync(sender, reports, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Report {ReportId} is stored, but the staff couldn't be told by email", reports[0].Report.Id);
        }
    }

    private sealed record Reported(string Account, List<ImagePost> Posts, List<Comment> Comments);

    private async Task<List<Reported>> ReportedAsync(HttpRequest request, Uri server, List<string> named, CancellationToken cancellationToken)
    {
        var usernames = named.Select(x => urls.LocalUsernameOf(x, request)?.ToLowerInvariant()).OfType<string>().Where(x => !x.Contains('\0')).Distinct().ToList();
        // Suspended and deleted accounts, and what they posted, aren't found.
        var accounts = await db.LocalUsers.AsNoTracking().Where(x => usernames.Contains(x.Username.ToLower())).ToListAsync(cancellationToken);

        List<Guid> postIds = [];
        foreach (var uri in named)
        {
            if (await InboundChecks.LocalPostIdAsync(db, urls, uri, request, cancellationToken) is { } postId)
            {
                postIds.Add(postId);
            }
        }

        var posts = await db.ImagePosts.AsNoTracking().Include(x => x.Owner).Where(x => postIds.Contains(x.Id)).ToListAsync(cancellationToken);
        var comments = await db.Comments.AsNoTracking()
            .Include(x => x.LocalUser)
            .Include(x => x.RemotePost!).ThenInclude(x => x.RemoteActor)
            .Where(x => named.Contains(x.Uri))
            .ToListAsync(cancellationToken);

        // Someone on another server counts for what they wrote on a post here.
        var writers = comments.Where(x => x.RemoteActorId is not null && x.PostId is not null && named.Contains(x.RemoteActorId)).Select(x => x.RemoteActorId!).Distinct().ToList();

        var sender = server.OriginalString;
        var followed = new Dictionary<Guid, bool>();
        List<ImagePost> seenPosts = [];
        foreach (var post in posts)
        {
            if (await ReachedAsync(post.Visibility, post.OwnerId, post.Mentions))
            {
                seenPosts.Add(post);
            }
        }

        List<Comment> seenComments = [];
        foreach (var comment in comments)
        {
            if (InboundChecks.SameOrigin(comment.RemoteActorId ?? comment.RemotePost?.RemoteActor?.Uri ?? string.Empty, sender)
                || await ReachedAsync(comment.Visibility, comment.LocalUserId, comment.Mentions))
            {
                seenComments.Add(comment);
            }
        }

        // With no account named, it's about whoever posted what is.
        if (accounts.Count == 0 && writers.Count == 0)
        {
            accounts = [.. seenPosts.Select(x => x.Owner).Concat(seenComments.Select(x => x.LocalUser)).OfType<LocalUser>().DistinctBy(x => x.Id)];
            writers = [.. seenComments.Where(x => x.RemoteActorId is not null && x.PostId is not null).Select(x => x.RemoteActorId!).Distinct()];
        }

        return [.. accounts
            .Select(x => new Reported(
                urls.Absolute(request, $"/users/{x.Username}"),
                [.. seenPosts.Where(p => p.OwnerId == x.Id)],
                [.. seenComments.Where(c => c.LocalUserId == x.Id)]))
            .Concat(writers.Select(x => new Reported(x, [], [.. seenComments.Where(c => c.RemoteActorId == x)])))
            .Take(MaxAccounts)];

        // Whether something with this visibility could have reached the sender's server.
        async Task<bool> ReachedAsync(PostVisibility visibility, Guid? authorId, List<PostMention> mentions)
        {
            if (visibility.IsLinkReadable() || mentions.Any(x => InboundChecks.SameOrigin(x.Uri, sender)))
            {
                return true;
            }

            if (visibility != PostVisibility.FollowersOnly || authorId is not { } author)
            {
                return false;
            }

            if (!followed.TryGetValue(author, out var known))
            {
                var start = server.GetLeftPart(UriPartial.Authority) + "/";
                known = followed[author] = await db.FollowRequests.AnyAsync(
                    x => x.LocalUserId == author && x.FollowerUserId == null && x.Approved && !x.Rejected && x.RemoteActorId.StartsWith(start), cancellationToken);
            }

            return known;
        }
    }

    // Every id in the activity's object, which can be one or a list, each a string or an object with an id.
    private static List<string> NamedBy(JsonElement activity)
    {
        if (!activity.TryGetProperty("object", out var named))
        {
            return [];
        }

        return [.. (named.ValueKind == JsonValueKind.Array ? named.EnumerateArray().AsEnumerable() : [named])
            .Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : InboundChecks.Text(x, "id"))
            .Where(x => !string.IsNullOrWhiteSpace(x) && !x.Contains('\0'))
            .Select(x => x!)
            .Distinct()
            .Take(MaxNamed)];
    }

    private static string ReasonOf(JsonElement activity)
    {
        var text = new[] { "content", "summary" }
            .Select(x => InboundChecks.Text(activity, x)?.Replace("\0", string.Empty).Trim())
            .FirstOrDefault(x => !string.IsNullOrEmpty(x));
        if (text is null)
        {
            return "Remote moderation report received via ActivityPub Flag.";
        }

        if (text.Length <= MaxReasonLength)
        {
            return text;
        }

        // Not between the halves of a character that takes two.
        return text[..(char.IsHighSurrogate(text[MaxReasonLength - 1]) ? MaxReasonLength - 1 : MaxReasonLength)];
    }

    private List<string> LinksTo(HttpRequest request, Reported reported)
        => [.. reported.Posts.Select(x => $"Photo: {urls.Absolute(request, $"/photo/{x.Id}")}")
            .Concat(reported.Comments.Select(x => $"Comment on: {urls.Absolute(request, x.PostId is { } post ? $"/photo/{post}" : $"/remote/{x.RemotePostId}")}"))];
}
