using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>One of an account's other accounts, as Settings lists it.</summary>
public sealed record AccountLink(string Uri, string Handle, string? ProfileUrl);

/// <summary>
/// An account's move settings: its aliases, where it moved, and when it can next move. <paramref name="FollowersLeft"/> is
/// how many people here still follow an account that moved: moving to the same account again takes them along.
/// </summary>
public sealed record MigrationState(IReadOnlyList<AccountLink> Aliases, AccountLink? MovedTo, DateTimeOffset? NextMoveUtc, int FollowersLeft = 0);

/// <summary>
/// Moving accounts between servers, as Mastodon does it (<c>MoveService</c>, <c>ActivityPub::Activity::Move</c>).
/// <list type="bullet">
/// <item>The new account first lists the old one as an alias (<c>alsoKnownAs</c>), proving the same person holds both.</item>
/// <item>The old account then moves: it sets <c>movedTo</c>, sends an <c>Update</c> of itself and a <c>Move</c> to its
/// followers' servers and relays, and people here who follow it follow the new account instead. A moved account is
/// read-only until the move is cancelled.</item>
/// <item>A <c>Move</c> arriving from another server is acted on only if the target, fetched afresh, lists the old
/// account as an alias; people here who followed the old account then follow the new one.</item>
/// </list>
/// </summary>
public sealed class AccountMoves(
    AppDbContext db,
    IFollows follows,
    IRemoteActors remoteActors,
    IRelayService relays,
    PublicUrls urls,
    IClusterLock clusterLock,
    IOptions<AccountOptions> options,
    ILogger<AccountMoves> logger)
{
    public const int MaxAliases = 20;

    public async Task<MigrationState?> StateAsync(HttpRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null)
        {
            return null;
        }

        var uris = user.AlsoKnownAs.Append(user.MovedToUri).OfType<string>().ToList();
        var known = await db.RemoteActors.AsNoTracking().Where(x => uris.Contains(x.Uri)).ToDictionaryAsync(x => x.Uri, cancellationToken);
        var aliases = new List<AccountLink>();
        foreach (var uri in user.AlsoKnownAs)
        {
            aliases.Add(await LinkAsync(request, uri, known, cancellationToken));
        }

        var movedTo = user.MovedToUri is null ? null : await LinkAsync(request, user.MovedToUri, known, cancellationToken);
        return new MigrationState(aliases, movedTo, NextMoveUtc(user), movedTo is null ? 0 : await LocalFollowers(user).CountAsync(x => x.Approved, cancellationToken));
    }

    /// <summary>The handle and profile address of the account at <paramref name="uri"/>, for showing where an account moved.</summary>
    public async Task<AccountLink> DescribeAsync(HttpRequest request, string uri, CancellationToken cancellationToken = default)
    {
        var known = await db.RemoteActors.AsNoTracking().Where(x => x.Uri == uri).ToDictionaryAsync(x => x.Uri, cancellationToken);
        return await LinkAsync(request, uri, known, cancellationToken);
    }

    /// <summary>Adds another account of the person's as an alias, and tells followers' servers. Null on success.</summary>
    public async Task<string?> AddAliasAsync(HttpRequest request, Guid userId, string? handle, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null)
        {
            return "Account not found.";
        }

        var uri = await ActorUriAsync(request, handle, cancellationToken);
        if (uri is null)
        {
            return "Couldn't find that account. Check the handle, such as @name@server.example.";
        }

        if (uri == ActorUrl(request, user))
        {
            return "That's this account.";
        }

        if (user.AlsoKnownAs.Contains(uri))
        {
            return null;
        }

        if (user.AlsoKnownAs.Count >= MaxAliases)
        {
            return $"An account can list at most {MaxAliases} other accounts.";
        }

        user.AlsoKnownAs = [.. user.AlsoKnownAs, uri];
        QueueActorUpdate(request, user);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task RemoveAliasAsync(HttpRequest request, Guid userId, string uri, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null || !user.AlsoKnownAs.Contains(uri))
        {
            return;
        }

        user.AlsoKnownAs = user.AlsoKnownAs.Where(x => x != uri).ToList();
        QueueActorUpdate(request, user);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Moves the account to <paramref name="handle"/>, confirmed with the password, as Mastodon's account migration.
    /// The target must already list this account as an alias. Null on success, otherwise the error. Moving to the same account
    /// again, at any time, takes along the people here who were left behind when they couldn't all be moved.
    /// </summary>
    public async Task<string?> MoveAsync(HttpRequest request, Guid userId, string? handle, string? password, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null)
        {
            return "Account not found.";
        }

        const string wrongPassword = "Current password is incorrect.";
        var proven = user.PasswordHash;
        if (!string.IsNullOrEmpty(proven)
            && await PasswordChecks.RunAsync(db, user, request.Headers.Authorization, password, wrongPassword, cancellationToken) is { } wrong)
        {
            return wrong;
        }

        // An account that's moved can be carrying on with that move, which is known once its target is.
        if (user.MovedToUri is null && NextMoveUtc(user) is { } next)
        {
            return MovedRecently(next);
        }

        var target = await FreshTargetAsync(request, handle, cancellationToken);
        if (target is null)
        {
            return "Couldn't find that account. Check the handle, such as @name@server.example.";
        }

        var actorUrl = ActorUrl(request, user);
        var (targetUri, targetAliases) = target.Local is { } local
            ? (ActorUrl(request, local), local.AlsoKnownAs)
            : (target.Remote!.Uri, target.Remote.AlsoKnownAs);
        if (targetUri == actorUrl)
        {
            return "That's this account.";
        }

        var again = user.MovedToUri == targetUri;
        if (again && !await LocalFollowers(user).AnyAsync(x => x.Approved, cancellationToken))
        {
            return "This account has already moved there.";
        }

        if (!again && NextMoveUtc(user) is { } nextTo)
        {
            return MovedRecently(nextTo);
        }

        if (!targetAliases.Contains(actorUrl))
        {
            return $"That account doesn't list this one as an alias yet. On the new account, add {actorUrl} (or @{user.Username}@{urls.HandleDomain(request)}) as an account it's moving from, then try again.";
        }

        if (target.Remote is { } remote && await InboundChecks.IsBlockedAsync(db, remote.Uri, cancellationToken))
        {
            return "That account's server is blocked here.";
        }

        var refused = await AccountLock.RunAsync(db, user, async () =>
        {
            // The password may have been reset, or the account moved, while the other server was being asked.
            if (!user.IsActive || !Passwords.StillMatches(password, proven, user.PasswordHash))
            {
                return wrongPassword;
            }

            if (again)
            {
                return user.MovedToUri == targetUri ? null : "The move has been cancelled.";
            }

            if (NextMoveUtc(user) is { } nextMove)
            {
                return MovedRecently(nextMove);
            }

            user.MovedToUri = targetUri;
            user.LastMoveUtc = DateTimeOffset.UtcNow;
            QueueActorUpdate(request, user);
            await QueueMoveAsync(request, user, targetUri, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (refused is not null)
        {
            return refused;
        }

        // The move is made by now, whatever comes of this.
        logger.LogInformation("Account {Username} moved to {Target}", user.Username, targetUri);
        return await MoveLocalFollowersAsync(request, user, target, cancellationToken) is > 0 and var left
            ? $"Your account has moved, but {(left == 1 ? "1 person" : $"{left} people")} here who followed it couldn't be moved with it. Move to the same account again to try them again."
            : null;
    }

    private static string MovedRecently(DateTimeOffset next) => $"You moved recently. You can move again after {next:d MMMM yyyy}.";

    /// <summary>
    /// Cancels the redirect, as Mastodon's "cancel redirect": the account is usable again and servers are told. Followers
    /// who already moved stay with the new account, and the cooldown still applies.
    /// </summary>
    public async Task CancelMoveAsync(HttpRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user?.MovedToUri is null)
        {
            return;
        }

        user.MovedToUri = null;
        QueueActorUpdate(request, user);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// A <c>Move</c> from another server, already checked as signed by its actor. People here who follow the actor
    /// follow its target instead, if the target (fetched afresh) lists the actor as an alias. False when
    /// it isn't done and should be sent again.
    /// </summary>
    public async Task<bool> HandleAsync(HttpRequest request, JsonElement activity, CancellationToken cancellationToken = default)
    {
        if (InboundChecks.Text(activity, "type") != "Move")
        {
            return true;
        }

        var origin = InboxTrust.ActorOf(activity);
        var targetUri = InboundChecks.IdOf(activity, "target");
        if (origin is null || targetUri is null || InboundChecks.IdOf(activity, "object") != origin || origin == targetUri)
        {
            return true;
        }

        var actor = await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == origin, cancellationToken);
        var cooldown = TimeSpan.FromDays(Math.Max(0, options.Value.IncomingMoveCooldownDays));
        if (actor is null || HandledLately())
        {
            return true;
        }

        var target = await FreshTargetAsync(request, targetUri, cancellationToken);
        if (target?.Remote?.Id == actor.Id)
        {
            // Its server gave the same account a new id, and what's kept about it already has it.
            return true;
        }

        var aliases = target?.Local?.AlsoKnownAs ?? target?.Remote?.AlsoKnownAs;
        if (target is null || aliases is null || !aliases.Contains(origin)
            || (target.Remote is { } remote && await InboundChecks.IsBlockedAsync(db, remote.Uri, cancellationToken)))
        {
            logger.LogInformation("Ignored a Move from {Origin} to {Target}: the target doesn't list it as an alias", origin, targetUri);
            return true;
        }

        // One at a time for each account. Another that arrives meanwhile is to be sent again: if this one leaves anyone
        // behind, its own sender may have stopped listening.
        await using var held = await clusterLock.TryAcquireAsync($"move:{origin}", cancellationToken);
        if (held is null)
        {
            return false;
        }

        // As it is now: one may have finished since, or the account's row been replaced.
        db.ChangeTracker.Clear();
        actor = await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == origin, cancellationToken);
        if (actor is null || HandledLately() || target.Remote?.Id == actor.Id)
        {
            return true;
        }

        var movedTo = actor.MovedToUri = target.Local is { } local ? ActorUrl(request, local) : target.Remote!.Uri;
        await db.SaveChangesAsync(cancellationToken);

        var followerIds = await Following().Select(x => x.LocalUserId).ToListAsync(cancellationToken);
        var moved = 0;
        List<Exception> failures = [];
        foreach (var followerId in followerIds)
        {
            // Each on their own: what one left unsaved isn't the next one's to save.
            db.ChangeTracker.Clear();
            try
            {
                if (await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == followerId, cancellationToken) is not { } follower)
                {
                    continue;
                }

                if (await RefollowAsync(request, follower, target, cancellationToken))
                {
                    moved++;
                }

                await follows.UnfollowAsync(request, follower, new FollowTarget(null, actor), cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failures.Add(ex);
            }
        }

        db.ChangeTracker.Clear();
        if (failures.Count > 0)
        {
            // Not handled yet: the sender is told, and when it sends the Move again, those left behind are moved.
            throw new AggregateException($"{failures.Count} people here couldn't be moved from {origin} to {movedTo}", failures);
        }

        // Followers can join it while this runs, when its rows under two ids become one.
        if (await Following().AnyAsync(x => x.LocalUser != null, cancellationToken))
        {
            return false;
        }

        if (await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == origin, cancellationToken) is { } handledActor)
        {
            handledActor.MoveHandledUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }

        logger.LogInformation("{Origin} moved to {Target}; {Count} people here now follow the new account", origin, movedTo, moved);

        return true;

        bool HandledLately() => actor?.MoveHandledUtc is { } handled && DateTimeOffset.UtcNow - handled < cooldown;

        IQueryable<RemoteFollow> Following() => db.RemoteFollows.Where(x => x.RemoteActor!.Uri == origin);
    }

    // Follows and requests by people here of a local account that moved, from before it did: someone who has followed it
    // since wasn't left behind.
    private IQueryable<FollowRequest> LocalFollowers(LocalUser user)
        => db.FollowRequests.Where(x => x.LocalUserId == user.Id && x.FollowerUserId != null && !x.Rejected && x.CreatedUtc <= user.LastMoveUtc);

    // People here who follow a local account that moved: they follow the new account, and stop following this one. Returns
    // how many couldn't be moved.
    private async Task<int> MoveLocalFollowersAsync(HttpRequest request, LocalUser user, FollowTarget target, CancellationToken cancellationToken)
    {
        var failed = 0;
        foreach (var (id, following) in (await LocalFollowers(user).Select(x => new { x.Id, x.Approved }).ToListAsync(cancellationToken)).Select(x => (x.Id, x.Approved)))
        {
            // Each on their own: what one left unsaved isn't the next one's to save, and those left can be moved later.
            db.ChangeTracker.Clear();
            try
            {
                if (await db.FollowRequests.FirstOrDefaultAsync(x => x.Id == id && !x.Rejected, cancellationToken) is not { } row)
                {
                    continue;
                }

                if (row.Approved && await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == row.FollowerUserId, cancellationToken) is { } follower)
                {
                    await RefollowAsync(request, follower, target, cancellationToken);
                }

                db.FollowRequests.Remove(row);
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failed += following ? 1 : 0;
                logger.LogWarning(ex, "Moving a follower of {Username} here to its new account failed", user.Username);
            }
        }

        db.ChangeTracker.Clear();
        return failed;
    }

    // As Mastodon's FollowMigrationService: a follow of a local target is approved at once, even of a locked account,
    // since its owner asked for these followers; a remote target gets a Follow like any other.
    private async Task<bool> RefollowAsync(HttpRequest request, LocalUser follower, FollowTarget target, CancellationToken cancellationToken)
    {
        if (target.Local is { } local)
        {
            if (local.Id == follower.Id)
            {
                return false;
            }

            var existing = await db.FollowRequests.FirstOrDefaultAsync(x => x.LocalUserId == local.Id && x.FollowerUserId == follower.Id, cancellationToken);
            if (existing is null)
            {
                db.FollowRequests.Add(new FollowRequest
                {
                    LocalUserId = local.Id,
                    FollowerUserId = follower.Id,
                    RemoteActorId = ActorUrl(request, follower),
                    RemoteInbox = string.Empty,
                    ActivityId = $"local-follow:{Guid.NewGuid():N}",
                    Approved = true,
                    ApprovedUtc = DateTimeOffset.UtcNow
                });
            }
            else
            {
                existing.Rejected = false;
                existing.RejectedUtc = null;
                existing.RejectionReason = null;
                existing.Approved = true;
                existing.ApprovedUtc ??= DateTimeOffset.UtcNow;
            }

            await db.SaveChangesAsync(cancellationToken);
            return true;
        }

        await follows.FollowAsync(request, follower, target, cancellationToken);
        return true;
    }

    // The target as it is now: a local account, or a remote one fetched again so its aliases are current.
    private async Task<FollowTarget?> FreshTargetAsync(HttpRequest request, string? handleOrUri, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(handleOrUri))
        {
            return null;
        }

        var target = await follows.ResolveAsync(handleOrUri, request, cancellationToken);
        if (target?.Remote is not { } remote)
        {
            return target;
        }

        var fresh = await remoteActors.GetAsync(remote.Uri, refresh: true, cancellationToken);
        return fresh is null ? null : new FollowTarget(null, fresh);
    }

    private async Task<string?> ActorUriAsync(HttpRequest request, string? handle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            return null;
        }

        var target = await follows.ResolveAsync(handle, request, cancellationToken);
        return target?.Local is { } local ? ActorUrl(request, local) : target?.Remote?.Uri;
    }

    private async Task<AccountLink> LinkAsync(HttpRequest request, string uri, Dictionary<string, RemoteActor> known, CancellationToken cancellationToken)
    {
        if (known.TryGetValue(uri, out var actor))
        {
            return new AccountLink(uri, actor.Handle, actor.ProfileUrl ?? uri);
        }

        var target = await follows.ResolveAsync(uri, request, cancellationToken);
        if (target?.Local is { } local)
        {
            return new AccountLink(uri, $"@{local.Username}@{urls.HandleDomain(request)}", $"/@{local.Username}");
        }

        if (target?.Remote is { } remote)
        {
            return new AccountLink(uri, remote.Handle, remote.ProfileUrl ?? uri);
        }

        return new AccountLink(uri, uri, uri);
    }

    private DateTimeOffset? NextMoveUtc(LocalUser user)
    {
        if (user.LastMoveUtc is not { } last || options.Value.MoveCooldownDays <= 0)
        {
            return null;
        }

        var next = last.AddDays(options.Value.MoveCooldownDays);
        return next > DateTimeOffset.UtcNow ? next : null;
    }

    // Mastodon's reach for a Move: the followers' inboxes and relays.
    private async Task QueueMoveAsync(HttpRequest request, LocalUser user, string targetUri, CancellationToken cancellationToken)
    {
        var actorUrl = ActorUrl(request, user);
        var id = $"{actorUrl}#moves/{Guid.NewGuid():N}";
        var payload = JsonSerializer.Serialize(ActivityPubJson.Document(new
        {
            id,
            type = "Move",
            actor = actorUrl,
            @object = actorUrl,
            target = targetUri
        }));

        var followers = await db.FollowRequests
            .Where(x => x.LocalUserId == user.Id && x.Approved && x.FollowerUserId == null && x.RemoteInbox != "")
            .Select(x => x.RemoteInbox)
            .ToListAsync(cancellationToken);
        var inboxes = followers.Concat(await relays.ListRelayInboxesAsync(cancellationToken))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal);
        foreach (var inbox in inboxes)
        {
            db.FederatedActivities.Add(new FederatedActivity
            {
                ActivityId = $"{id}:{Guid.NewGuid():N}",
                Username = user.Username,
                Type = "Move",
                PayloadJson = payload,
                DestinationInbox = inbox,
                Direction = ActivityDirection.Outbound
            });
        }
    }

    // The delivery service expands this into an Update of the actor to each follower, as for profile edits.
    private void QueueActorUpdate(HttpRequest request, LocalUser user)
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

    private string ActorUrl(HttpRequest request, LocalUser user) => urls.Absolute(request, $"/users/{user.Username}");
}
