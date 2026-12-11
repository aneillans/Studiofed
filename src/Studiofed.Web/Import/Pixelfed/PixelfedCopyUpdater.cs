using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Import.Pixelfed;

public sealed class PixelfedCopyUpdateOptions
{
    /// <summary>Only these accounts' posts; empty for all.</summary>
    public IReadOnlyCollection<string> Users { get; init; } = [];

    /// <summary>Time between one post's deliveries and the next, so followers' servers aren't sent everything at once.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(2);

    public bool DryRun { get; init; }
}

public sealed record PixelfedCopyUpdateReport(int Posts, int Deliveries, TimeSpan Spread);

/// <summary>
/// After the cut-over, tells the servers holding imported posts that each post changed, so they replace the image
/// links they kept (Pixelfed's storage) with Studiofed's. Mastodon applies an Update whose object has a newer
/// <c>updated</c> time and downloads attachments whose URLs changed; Pixelfed swaps its links to the new ones. Each
/// post's Update is queued for its owner's followers' servers (and relays, for public posts) like an edit, and the
/// delivery worker of the running server sends them, spread out by <see cref="PixelfedCopyUpdateOptions.Interval"/>.
/// </summary>
public sealed class PixelfedCopyUpdater(
    AppDbContext db,
    IActivityPubService activityPub,
    IRelayService relays,
    IOptions<FederationOptions> federation)
{
    public async Task<PixelfedCopyUpdateReport> RunAsync(PixelfedCopyUpdateOptions options, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(federation.Value.PublicBaseUrl, UriKind.Absolute, out var target))
        {
            throw new PixelfedImportException("Set Federation:PublicBaseUrl to the address Studiofed now serves.");
        }

        var context = new DefaultHttpContext();
        context.Request.Scheme = target.Scheme;
        context.Request.Host = new HostString(target.Authority);
        var request = context.Request;

        var users = options.Users.Select(x => x.ToLowerInvariant()).ToList();
        var posts = await db.ImagePosts
            .Include(x => x.Owner)
            .Include(x => x.Media)
            .Where(x => x.LegacyUri != null
                && (x.Visibility == PostVisibility.Public || x.Visibility == PostVisibility.Unlisted || x.Visibility == PostVisibility.FollowersOnly))
            .Where(x => users.Count == 0 || users.Contains(x.Owner!.Username.ToLower()))
            .OrderBy(x => x.CreatedUtc)
            .ToListAsync(cancellationToken);

        var relayInboxes = await relays.ListRelayInboxesAsync(cancellationToken);
        var inboxesByOwner = new Dictionary<Guid, List<string>>();
        var start = DateTimeOffset.UtcNow;
        var deliveries = 0;
        var index = 0;

        foreach (var post in posts)
        {
            if (!inboxesByOwner.TryGetValue(post.OwnerId, out var followers))
            {
                // One delivery per server inbox: followers on the same server usually share an inbox.
                followers = await db.FollowRequests.AsNoTracking()
                    .Where(x => x.LocalUserId == post.OwnerId && x.Approved && x.FollowerUserId == null && x.RemoteInbox != "")
                    .Select(x => x.RemoteInbox)
                    .Distinct()
                    .ToListAsync(cancellationToken);
                inboxesByOwner[post.OwnerId] = followers;
            }

            var inboxes = post.Visibility == PostVisibility.Public ? followers.Concat(relayInboxes).Distinct().ToList() : followers;
            if (inboxes.Count == 0)
            {
                continue;
            }

            var sendAt = start + (options.Interval * index++);
            deliveries += inboxes.Count;
            if (options.DryRun)
            {
                continue;
            }

            post.UpdatedUtc = sendAt;
            var payload = JsonSerializer.Serialize(activityPub.BuildUpdateActivity(request, post));
            foreach (var inbox in inboxes)
            {
                db.FederatedActivities.Add(new FederatedActivity
                {
                    ActivityId = $"{post.Id}:update:{Guid.NewGuid():N}",
                    Username = post.Owner!.Username,
                    Type = "Update",
                    PayloadJson = payload,
                    DestinationInbox = inbox,
                    Direction = ActivityDirection.Outbound,
                    NextRetryUtc = sendAt
                });
            }

            await db.SaveChangesAsync(cancellationToken);
        }

        return new PixelfedCopyUpdateReport(index, deliveries, index > 1 ? options.Interval * (index - 1) : TimeSpan.Zero);
    }
}
