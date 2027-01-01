using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>
/// Suspending, lifting suspensions and deleting local accounts, as Mastodon does them.
/// <list type="bullet">
/// <item>Suspension hides the account and everything it posted (the query filters in <see cref="AppDbContext"/>),
/// ends its sessions and tells its followers' servers with an Update of the actor marked <c>suspended</c>. It's
/// deleted after <see cref="AccountOptions.SuspendedDeletionDays"/> unless lifted.</item>
/// <item>Deletion (by the owner, by an admin, or when a suspension runs out) clears the profile, ends sessions and
/// sends a Delete of the actor to every server that follows it or that it follows, and to relays. The row stays as a
/// tombstone holding the username and the keys that sign the Delete. <see cref="PurgeAsync"/> then removes the
/// posts, images and everything else, in the background.</item>
/// </list>
/// </summary>
public sealed class Accounts(
    AppDbContext db,
    IMediaStorage storage,
    IRelayService relays,
    PublicUrls urls,
    IActivityPubService activityPub,
    IOptions<AccountOptions> options,
    ILogger<Accounts> logger)
{
    private const int PostsPerPage = 50;

    /// <summary>
    /// The admin list: accounts in username order after <paramref name="after"/>, and the username to continue from when
    /// there are more. Deleted ones only when <paramref name="state"/> is "deleted".
    /// </summary>
    public async Task<(IReadOnlyList<LocalUser> Users, string? Next)> ListAsync(string? search, bool byEmail, string? state, UserRole? role, string? after, int limit, CancellationToken cancellationToken = default)
    {
        var query = db.LocalUsers.IgnoreQueryFilters().AsNoTracking();
        query = state switch
        {
            "deleted" => query.Where(x => x.DeletedUtc != null),
            "suspended" => query.Where(x => x.DeletedUtc == null && x.SuspendedUtc != null),
            "active" => query.Where(x => x.DeletedUtc == null && x.SuspendedUtc == null),
            _ => query.Where(x => x.DeletedUtc == null)
        };
        if (role is not null)
        {
            query = query.Where(x => x.Role == role);
        }

        var text = (search ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();
        if (text.Length > 0)
        {
            query = query.Where(x => x.Username.ToLower().Contains(text) || x.DisplayName.ToLower().Contains(text) || (byEmail && x.Email != null && x.Email.ToLower().Contains(text)));
        }

        if (!string.IsNullOrEmpty(after))
        {
#pragma warning disable CA1309 // Becomes SQL, in the database's order as the rows are.
            query = query.Where(x => string.Compare(x.Username, after) > 0);
#pragma warning restore CA1309
        }

        // One more than asked for shows whether there's another page.
        var rows = await query.OrderBy(x => x.Username).Take(limit + 1).ToListAsync(cancellationToken);
        return rows.Count > limit ? (rows[..limit], rows[limit - 1].Username) : (rows, null);
    }

    /// <summary>The owner deletes their own account, confirming with their username and password as on Mastodon.</summary>
    public async Task<string?> DeleteOwnAsync(HttpRequest request, Guid userId, string? username, string? password, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null)
        {
            return "Account not found.";
        }

        var given = (username ?? string.Empty).Trim().TrimStart('@');
        var handle = $"{user.Username}@{urls.HandleDomain(request)}";
        if (!string.Equals(given, user.Username, StringComparison.OrdinalIgnoreCase) && !string.Equals(given, handle, StringComparison.OrdinalIgnoreCase))
        {
            return "Type your username to confirm.";
        }

        if (!string.IsNullOrEmpty(user.PasswordHash)
            && await PasswordChecks.RunAsync(db, user, request.Headers.Authorization, password, "Current password is incorrect.", cancellationToken) is { } wrong)
        {
            return wrong;
        }

        if (user.Role == UserRole.Admin && !await OtherAdminExistsAsync(user.Id, cancellationToken))
        {
            return "You're the only admin. Make someone else an admin before deleting your account.";
        }

        // It may have been reset while the old one was being checked.
        var proven = user.PasswordHash;
        return await MarkDeletedAsync(user, urls.Base(request), () => Passwords.StillMatches(password, proven, user.PasswordHash) ? null : "Current password is incorrect.", cancellationToken);
    }

    public async Task<string?> SuspendAsync(HttpRequest request, Guid userId, Guid? actingUserId, CancellationToken cancellationToken = default)
    {
        var (user, error) = await TargetAsync(userId, actingUserId, cancellationToken);
        if (user is null)
        {
            return error;
        }

        if (user.SuspendedUtc is not null)
        {
            return null;
        }

        return await AccountLock.RunAsync(db, user, async () =>
        {
            if (user.DeletedUtc is not null)
            {
                return "Account not found.";
            }

            if (user.SuspendedUtc is not null)
            {
                return null;
            }

            user.SuspendedUtc = DateTimeOffset.UtcNow;
            user.LifecycleBaseUrl = urls.Base(request);
            await EndSessionsAsync(user.Id, cancellationToken);
            QueueActorUpdate(user, request);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Suspended account {Username}", user.Username);
            return null;
        }, cancellationToken);
    }

    public async Task<string?> UnsuspendAsync(HttpRequest request, Guid userId, Guid? actingUserId = null, CancellationToken cancellationToken = default)
    {
        var (user, error) = await TargetAsync(userId, actingUserId, cancellationToken);
        if (user is null)
        {
            return error;
        }

        if (user.SuspendedUtc is null)
        {
            return null;
        }

        user.SuspendedUtc = null;
        user.LifecycleBaseUrl = null;
        QueueActorUpdate(user, request);
        await RemoteActorIds.AskPendingAsync(db, user, activityPub, request, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Lifted the suspension of {Username}", user.Username);
        return null;
    }

    /// <summary>An admin deletes an account now, suspended or not.</summary>
    public async Task<string?> DeleteAsync(HttpRequest request, Guid userId, Guid? actingUserId, CancellationToken cancellationToken = default)
    {
        var (user, error) = await TargetAsync(userId, actingUserId, cancellationToken);
        if (user is null)
        {
            return error;
        }

        await MarkDeletedAsync(user, urls.Base(request), () => null, cancellationToken);
        return null;
    }

    /// <summary>
    /// An admin (or the ops token) gives an account a role. Nobody changes their own, and the last admin stays one.
    /// </summary>
    public async Task<string?> SetRoleAsync(Guid userId, UserRole role, Guid? actingUserId, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(role))
        {
            return "Unknown role.";
        }

        var (user, error) = await TargetAsync(userId, actingUserId, cancellationToken);
        if (user is null)
        {
            return error;
        }

        if (user.Role == UserRole.Admin && role != UserRole.Admin && !await OtherAdminExistsAsync(user.Id, cancellationToken))
        {
            return "This is the only admin. Make someone else an admin first.";
        }

        if (user.Role != role)
        {
            logger.LogInformation("Changed the role of {Username} from {OldRole} to {NewRole}", user.Username, user.Role, role);
            user.Role = role;
            await db.SaveChangesAsync(cancellationToken);
        }

        return null;
    }

    /// <summary>
    /// Deletes suspended accounts whose time is up, then purges up to <paramref name="maxAccounts"/> deleted ones.
    /// Returns how many accounts it worked on.
    /// </summary>
    public async Task<int> RunDueAsync(int maxAccounts = 5, CancellationToken cancellationToken = default)
    {
        var worked = 0;
        var days = options.Value.SuspendedDeletionDays;
        if (days > 0)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
            var expired = await db.LocalUsers.IgnoreQueryFilters()
                .Where(x => x.SuspendedUtc != null && x.SuspendedUtc < cutoff && x.DeletedUtc == null)
                .OrderBy(x => x.SuspendedUtc)
                .Take(maxAccounts)
                .ToListAsync(cancellationToken);
            foreach (var user in expired)
            {
                await MarkDeletedAsync(user, user.LifecycleBaseUrl, () => user.SuspendedUtc is null ? "No longer suspended." : null, cancellationToken);
                worked++;
            }
        }

        var due = await db.LocalUsers.IgnoreQueryFilters()
            .Where(x => x.DeletedUtc != null && x.PurgedUtc == null)
            .OrderBy(x => x.DeletedUtc)
            .Select(x => x.Id)
            .Take(maxAccounts)
            .ToListAsync(cancellationToken);
        foreach (var id in due)
        {
            await PurgeAsync(id, cancellationToken);
            worked++;
        }

        return worked;
    }

    /// <summary>
    /// Removes what a deleted account left: its posts and their images, its comments, likes and follows, its avatar,
    /// invites and sessions. The Delete it sent stays queued, and the row stays as the tombstone.
    /// </summary>
    public async Task PurgeAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null || user.DeletedUtc is null || user.PurgedUtc is not null)
        {
            return;
        }

        while (true)
        {
            var posts = await db.ImagePosts.IgnoreQueryFilters()
                .Include(x => x.Media)
                .Where(x => x.OwnerId == userId)
                .OrderBy(x => x.Id)
                .Take(PostsPerPage)
                .ToListAsync(cancellationToken);
            if (posts.Count == 0)
            {
                break;
            }

            foreach (var image in posts.SelectMany(x => x.Media).Where(x => !string.IsNullOrEmpty(x.ObjectKey)))
            {
                await DeleteObjectAsync(image.ObjectKey, renditions: true, cancellationToken);
            }

            db.ImagePosts.RemoveRange(posts);
            await db.SaveChangesAsync(cancellationToken);
        }

        if (MediaUrls.ExtractAvatarObjectKey(user.ImageUrl) is { } header)
        {
            await DeleteObjectAsync(header, renditions: false, cancellationToken);
        }

        if (MediaUrls.ExtractAvatarObjectKey(user.IconUrl) is { } avatar)
        {
            await DeleteObjectAsync(avatar, renditions: false, cancellationToken);
            if (Avatars.SmallKey(avatar) is { } small)
            {
                await DeleteObjectAsync(small, renditions: false, cancellationToken);
            }
        }

        // Images uploaded through the Mastodon API and never posted.
        var unposted = await db.PendingMedia.IgnoreQueryFilters().Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken);
        foreach (var upload in unposted)
        {
            await DeleteObjectAsync(upload.ObjectKey, renditions: false, cancellationToken);
        }

        db.PendingMedia.RemoveRange(unposted);
        db.SubmissionKeys.RemoveRange(await db.SubmissionKeys.IgnoreQueryFilters().Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        db.Comments.RemoveRange(await db.Comments.IgnoreQueryFilters().Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        db.LikeActivities.RemoveRange(await db.LikeActivities.IgnoreQueryFilters().Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        db.RemotePostLikes.RemoveRange(await db.RemotePostLikes.IgnoreQueryFilters().Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        db.AnnounceActivities.RemoveRange(await db.AnnounceActivities.IgnoreQueryFilters().Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        var boosts = await db.RemotePostBoosts.IgnoreQueryFilters().Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken);
        db.RemotePostBoosts.RemoveRange(boosts);
        db.FollowRequests.RemoveRange(await db.FollowRequests.Where(x => x.LocalUserId == userId || x.FollowerUserId == userId).ToListAsync(cancellationToken));
        db.RemoteFollows.RemoveRange(await db.RemoteFollows.Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        db.Invites.RemoveRange(await db.Invites.Where(x => x.CreatedById == userId).ToListAsync(cancellationToken));
        db.Albums.RemoveRange(await db.Albums.IgnoreQueryFilters().Where(x => x.OwnerId == userId).ToListAsync(cancellationToken));
        db.UserSessions.RemoveRange(await db.UserSessions.Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        db.Passkeys.RemoveRange(await db.Passkeys.IgnoreQueryFilters().Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        db.RecoveryCodes.RemoveRange(await db.RecoveryCodes.IgnoreQueryFilters().Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        db.AppTokens.RemoveRange(await db.AppTokens.Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        db.OAuthCodes.RemoveRange(await db.OAuthCodes.Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));
        db.PasswordResetTokens.RemoveRange(await db.PasswordResetTokens.Where(x => x.LocalUserId == userId).ToListAsync(cancellationToken));

        // Its outbox entries (the null-destination records); deliveries still queued, the Delete among them, stay.
        db.FederatedActivities.RemoveRange(await db.FederatedActivities
            .Where(x => x.Username == user.Username && x.Direction == ActivityDirection.Outbound && x.DestinationInbox == null && x.Type != "ProfileUpdateFanout")
            .ToListAsync(cancellationToken));

        user.IconUrl = null;
        user.ImageUrl = null;
        user.TotpSecret = null;
        user.TotpEnabledUtc = null;
        user.TotpLastStep = null;
        user.TwoFactorEnabled = false;
        user.PurgedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await RemotePosts.DropUnkeptAsync(db, [.. boosts.Select(x => x.RemotePostId)], cancellationToken);
        logger.LogInformation("Removed the data of deleted account {Username}", user.Username);
    }

    // The account an admin or moderator acts on. Moderators can't act on other moderators or admins, as on Mastodon,
    // where a role only manages accounts below it. A null acting user is the ops token, which can do anything.
    private async Task<(LocalUser? User, string? Error)> TargetAsync(Guid userId, Guid? actingUserId, CancellationToken cancellationToken)
    {
        if (userId == actingUserId)
        {
            return (null, "You can't do that to your own account.");
        }

        var user = await db.LocalUsers.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null || user.DeletedUtc is not null)
        {
            return (null, "Account not found.");
        }

        if (actingUserId is { } actingId && user.Role != UserRole.User)
        {
            var actingRole = await db.LocalUsers.IgnoreQueryFilters().Where(x => x.Id == actingId).Select(x => (UserRole?)x.Role).FirstOrDefaultAsync(cancellationToken);
            if (actingRole != UserRole.Admin)
            {
                return (null, "Only an admin can do that to a moderator or admin.");
            }
        }

        return (user, null);
    }

    private Task<bool> OtherAdminExistsAsync(Guid userId, CancellationToken cancellationToken)
        => db.LocalUsers.AnyAsync(x => x.Role == UserRole.Admin && x.Id != userId, cancellationToken);

    // refused says why not to after all, from the account as it is now.
    private Task<string?> MarkDeletedAsync(LocalUser user, string? baseUrl, Func<string?> refused, CancellationToken cancellationToken) => AccountLock.RunAsync(db, user, async () =>
    {
        if (user.DeletedUtc is not null)
        {
            return "Already deleted.";
        }

        if (refused() is { } reason)
        {
            return reason;
        }

        var request = RequestFor(baseUrl);
        user.DeletedUtc = DateTimeOffset.UtcNow;
        user.LifecycleBaseUrl = baseUrl;
        user.Email = null;
        EmailChanges.Drop(db, user);
        user.PasswordHash = null;
        user.DisplayName = string.Empty;
        user.Summary = string.Empty;
        user.SummaryMentions = [];
        user.RenditionSweepRequestedUtc = null;
        await EndSessionsAsync(user.Id, cancellationToken);

        var payload = JsonSerializer.Serialize(DeleteActor(request, user));
        var inboxes = await InboxesAsync(user.Id, cancellationToken);
        foreach (var inbox in inboxes)
        {
            db.FederatedActivities.Add(new FederatedActivity
            {
                ActivityId = $"account-delete:{user.Id}:{Guid.NewGuid():N}",
                Username = user.Username,
                Type = "Delete",
                PayloadJson = payload,
                DestinationInbox = inbox,
                Direction = ActivityDirection.Outbound
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Deleted account {Username}; telling {Count} inboxes", user.Username, inboxes.Count);
        return null;
    }, cancellationToken);

    // Mastodon's reach for a Delete of the actor: followers' inboxes and relays, then the inboxes of those it follows
    // and of those its posts and comments mention.
    private async Task<IReadOnlyList<string>> InboxesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var followers = await db.FollowRequests
            .Where(x => x.LocalUserId == userId && x.Approved && x.FollowerUserId == null && x.RemoteInbox != "")
            .Select(x => x.RemoteInbox)
            .ToListAsync(cancellationToken);
        var following = await db.RemoteFollows
            .Where(x => x.LocalUserId == userId)
            .Select(x => x.RemoteActor!.SharedInbox ?? x.RemoteActor.Inbox)
            .ToListAsync(cancellationToken);
        var mentioned = (await db.ImagePosts.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.OwnerId == userId)
                .Select(x => x.Mentions)
                .ToListAsync(cancellationToken))
            .Concat(await db.Comments.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.LocalUserId == userId)
                .Select(x => x.Mentions)
                .ToListAsync(cancellationToken))
            .SelectMany(x => x)
            .Select(x => x.Inbox ?? string.Empty);
        var relayInboxes = (await relays.ListRelayInboxesAsync(cancellationToken)).Concat(await relays.ListUnusedRelayInboxesAsync(cancellationToken));
        return followers.Concat(relayInboxes).Concat(following).Concat(mentioned)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private object DeleteActor(HttpRequest request, LocalUser user)
    {
        var actorUrl = urls.Absolute(request, $"/users/{user.Username}");
        return ActivityPubJson.Document(new
        {
            id = $"{actorUrl}#delete",
            type = "Delete",
            actor = actorUrl,
            to = new[] { ActivityPubJson.PublicAudience },
            @object = actorUrl
        });
    }

    // The delivery service expands this into an Update of the actor to each follower, as it does for profile edits.
    private void QueueActorUpdate(LocalUser user, HttpRequest request)
    {
        db.FederatedActivities.Add(new FederatedActivity
        {
            ActivityId = $"profile-update-fanout:{user.Id}:{Guid.NewGuid():N}",
            Username = user.Username,
            Type = "ProfileUpdateFanout",
            PayloadJson = JsonSerializer.Serialize(new { UserId = user.Id, user.Username, request.Scheme, Host = request.Host.Value }),
            Direction = ActivityDirection.Outbound
        });
    }

    private async Task EndSessionsAsync(Guid userId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var session in await db.UserSessions.Where(x => x.LocalUserId == userId && x.RevokedUtc == null).ToListAsync(cancellationToken))
        {
            session.RevokedUtc = now;
        }

        // Apps and personal tokens too: they'd otherwise keep acting for the account.
        await AppAuthorizations.EndAccessAsync(db, userId, cancellationToken);
    }

    private async Task DeleteObjectAsync(string key, bool renditions, CancellationToken cancellationToken)
    {
        try
        {
            if (renditions)
            {
                await MediaRenditionService.RemoveStaleAsync(storage, key, null, keepCurrent: false, cancellationToken);
            }

            await storage.DeleteAsync(key, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Left in storage, which only costs space; the account is still gone from everywhere it showed.
            logger.LogWarning(ex, "Could not delete {Key} of a deleted account", key);
        }
    }

    // Addresses come from Federation:PublicBaseUrl when it's set; otherwise from the host the action came in on.
    /// <summary>A stand-in request for building activities outside one, at <paramref name="baseUrl"/>.</summary>
    internal static HttpRequest RequestFor(string? baseUrl)
    {
        var context = new DefaultHttpContext();
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            context.Request.Scheme = uri.Scheme;
            context.Request.Host = uri.IsDefaultPort ? new HostString(uri.Host) : new HostString(uri.Host, uri.Port);
        }
        else
        {
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("localhost");
        }

        return context.Request;
    }
}

/// <summary>Deletes expired suspensions and purges deleted accounts every minute, on one replica.</summary>
public sealed class AccountCleanupService(IServiceScopeFactory scopeFactory, IClusterLock clusterLock, ILogger<AccountCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await using var held = await clusterLock.TryAcquireAsync("account-cleanup", stoppingToken);
                if (held is null)
                {
                    continue;
                }

                using var scope = scopeFactory.CreateScope();
                var accounts = scope.ServiceProvider.GetRequiredService<Accounts>();
                while (await accounts.RunDueAsync(cancellationToken: stoppingToken) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Account cleanup failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
