using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// Which deliveries that were given up on, or cancelled, an administrator can put back in the queue. Sending one about
/// something that has since been deleted, restricted or taken back would bring it back on the other server, with nothing
/// to take it down again.
/// </summary>
public static class Requeueing
{
    private const string Changed = "What it's about has been changed, taken back or deleted since, so it can't be sent any more.";

    /// <summary>A transaction for <see cref="HoldAsync"/>, unless there's one already or the database has none.</summary>
    public static async Task<IDbContextTransaction?> BeginAsync(AppDbContext db, CancellationToken cancellationToken)
        => db.Database.IsNpgsql() && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;

    /// <summary>
    /// The delivery as it's stored now, held until the transaction ends along with the post it's about, so the post isn't
    /// deleted or restricted while its delivery is put back.
    /// </summary>
    public static async Task<FederatedActivity?> HoldAsync(AppDbContext db, Guid id, CancellationToken cancellationToken)
    {
        if (db.Database.IsNpgsql())
        {
            // The post first, as everything that holds both does.
            var about = await db.FederatedActivities.AsNoTracking().Where(x => x.Id == id).Select(x => new { x.ObjectKey, x.ActivityId }).FirstOrDefaultAsync(cancellationToken);
            if (PostIdOf(about?.ObjectKey, about?.ActivityId) is { } postId)
            {
                await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "ImagePosts" WHERE "Id" = {postId} FOR SHARE""", cancellationToken);
            }

            await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "FederatedActivities" WHERE "Id" = {id} FOR UPDATE""", cancellationToken);
        }

        var row = await db.FederatedActivities.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is not null && db.Database.IsNpgsql())
        {
            // The caller can have read it before.
            await db.Entry(row).ReloadAsync(cancellationToken);
        }

        return row;
    }

    /// <summary>Why the delivery can't be put back in the queue; null if it can.</summary>
    public static async Task<string?> WhyNotAsync(AppDbContext db, FederatedActivity row, CancellationToken cancellationToken)
    {
        if (row.DeliveryStatus == DeliveryStates.Withdrawn)
        {
            return Changed;
        }

        // What takes it back. Any inbox counts: a server that never got it has nothing of its own saying so. A post says
        // itself who may see it (below), and can be taken from some servers while others keep it.
        var postId = PostIdOf(row.ObjectKey, row.ActivityId);
        string[] takenBackBy = row.Type switch
        {
            "Create" or "Update" when postId is null => ["Delete"],
            "Announce" or "Like" or "Follow" => ["Undo"],
            "Accept" => ["Reject"],
            "Reject" => ["Accept"],
            // This one would end the follow made since.
            "Undo" => ["Follow"],
            _ => []
        };
        if (row.ObjectKey is { } key && await db.FederatedActivities.AnyAsync(x => x.ObjectKey == key
            && x.Direction == ActivityDirection.Outbound && x.CreatedUtc > row.CreatedUtc && takenBackBy.Contains(x.Type), cancellationToken))
        {
            return Changed;
        }

        // It was taken from that server, a newer version went there, or the post was sent there again after this Delete. By
        // server, as it keeps one copy for everyone on it, whichever of its inboxes that came to.
        string[] replacedBy = row.Type switch { "Create" => ["Delete"], "Update" => ["Delete", "Update"], "Delete" => ["Create", "Update"], _ => [] };
        if (replacedBy.Length > 0 && row.ObjectKey is not null && row.DestinationInbox is not null)
        {
            var later = await db.FederatedActivities
                .Where(x => x.ObjectKey == row.ObjectKey && x.Direction == ActivityDirection.Outbound && x.CreatedUtc > row.CreatedUtc && replacedBy.Contains(x.Type) && x.DestinationInbox != null
                    // One edit goes to several inboxes. And what was withdrawn or cancelled never got there.
                    && (x.Type != row.Type || x.PayloadJson != row.PayloadJson) && x.DeliveryStatus != DeliveryStates.Withdrawn && x.DeliveryStatus != DeliveryStates.CancelledByAdmin)
                .Select(x => x.DestinationInbox!)
                .Distinct()
                .ToListAsync(cancellationToken);
            var server = PostgresFederationMonitor.HostOf(row.DestinationInbox);
            if (later.Any(x => string.Equals(PostgresFederationMonitor.HostOf(x), server, StringComparison.OrdinalIgnoreCase)))
            {
                return Changed;
            }
        }

        // Made public again, it's nobody's to delete, though not every server that holds it has been sent anything since.
        // An unlisted one can still be taken from a relay.
        if (row.Type == "Delete" && postId is not null && await db.ImagePosts.AnyAsync(x => x.Id == postId && x.Visibility == PostVisibility.Public, cancellationToken))
        {
            return "The post is public again, so it isn't to be deleted there.";
        }

        if (row.Type is not ("Create" or "Update"))
        {
            return null;
        }

        if (postId is not null)
        {
            var post = await db.ImagePosts.Where(x => x.Id == postId).Select(x => new { x.OwnerId, x.Mentions, x.Visibility, x.UpdatedUtc }).FirstOrDefaultAsync(cancellationToken);
            if (post?.Visibility == PostVisibility.FollowersOnly && row.DestinationInbox is { } inbox
                && post.Mentions.All(x => x.Inbox != inbox) && !await IsFollowersAsync(db, post.OwnerId, inbox, cancellationToken))
            {
                return "The post is for followers only, and nobody it can be sent to there follows its author any more.";
            }

            return post switch
            {
                null => "The post isn't there any more, so this can't be sent.",
                { Visibility: PostVisibility.Private } => "The post is private now, so this can't be sent.",
                { Visibility: PostVisibility.FollowersOnly } when IsPublic(row.PayloadJson) => "The post is for followers only now, and this is from when anyone could see it.",
                { UpdatedUtc: { } edited } when IsFromBefore(row.PayloadJson, edited) => "The post has been edited since, and this is how it was before.",
                _ => null
            };
        }

        // A comment's key is its address. A profile's isn't one.
        return Uri.IsWellFormedUriString(row.ObjectKey, UriKind.Absolute) && row.Type == "Create"
            && !await db.Comments.AnyAsync(x => x.Uri == row.ObjectKey, cancellationToken)
                ? "The comment isn't there any more, so this can't be sent."
                : null;
    }

    // Whether posts for the owner's followers go to the inbox: someone's own, or their server's.
    private static async Task<bool> IsFollowersAsync(AppDbContext db, Guid ownerId, string inbox, CancellationToken cancellationToken)
        => await db.FollowRequests.AnyAsync(x => x.LocalUserId == ownerId && x.Approved && !x.Rejected && x.FollowerUserId == null
            && !db.BlockedUsers.Any(b => b.RemoteActorId == x.RemoteActorId && !b.ShadowSilence)
            && (x.RemoteInbox == inbox || db.RemoteActors.Any(a => a.Uri == x.RemoteActorId && a.SharedInbox == inbox)), cancellationToken);

    // Deliveries from before they had a key name the post at the start of their own id.
    private static Guid? PostIdOf(string? key, string? activityId)
        => Guid.TryParse(key ?? (activityId?.Split(':') is [var post, _, ..] ? post : null), out var id) ? id : null;

    // The post in it says when it was last edited.
    private static bool IsFromBefore(string payload, DateTimeOffset edited)
    {
        using var activity = InboundChecks.ParseObject(payload);
        // The database keeps the time a little less exactly.
        return activity is null
            || !activity.RootElement.TryGetProperty("object", out var note) || note.ValueKind != JsonValueKind.Object
            || !note.TryGetProperty("updated", out var updated) || updated.ValueKind != JsonValueKind.String
            || !updated.TryGetDateTimeOffset(out var at) || at < edited.AddMilliseconds(-1);
    }

    private static bool IsPublic(string payload)
    {
        using var activity = InboundChecks.ParseObject(payload);
        return activity is not null
            && InboundChecks.Strings(activity.RootElement, "to").Concat(InboundChecks.Strings(activity.RootElement, "cc")).Any(InboundChecks.PublicAddresses.Contains);
    }
}
