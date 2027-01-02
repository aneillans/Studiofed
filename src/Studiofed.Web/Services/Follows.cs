using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Studiofed.Web.Services;

public enum FollowState
{
    None,
    Pending,
    Following
}

/// <summary>Someone to follow: a user here, or an actor on another server.</summary>
public sealed record FollowTarget(LocalUser? Local, RemoteActor? Remote)
{
    public string Handle(string localDomain) => Local is not null ? $"@{Local.Username}@{localDomain}" : Remote!.Handle;
}

public sealed record FollowedAccount(FollowTarget Target, FollowState State, DateTimeOffset Since);

public interface IFollows
{
    /// <summary>
    /// Finds who <paramref name="query"/> names: "alice", "@alice", "@bob@mastodon.example", or an actor or
    /// profile URL. Local names and this server's own domain resolve to local users.
    /// </summary>
    Task<FollowTarget?> ResolveAsync(string query, HttpRequest request, CancellationToken cancellationToken = default);

    Task<FollowState> StateAsync(Guid viewerId, FollowTarget target, CancellationToken cancellationToken = default);

    /// <summary>
    /// Follows <paramref name="target"/>. A local follow is approved straight away unless they approve
    /// followers; a remote one sends Follow and stays pending until their server accepts.
    /// </summary>
    Task<FollowState> FollowAsync(HttpRequest request, LocalUser viewer, FollowTarget target, CancellationToken cancellationToken = default);

    Task UnfollowAsync(HttpRequest request, LocalUser viewer, FollowTarget target, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FollowedAccount>> ListFollowingAsync(Guid viewerId, CancellationToken cancellationToken = default);

    /// <summary>Actor ids <paramref name="userId"/> follows (accepted), for their following collection.</summary>
    /// <summary>
    /// The actor ids an account follows: local accounts first, then remote ones, each oldest first. Paged in the
    /// database: <paramref name="skip"/> counts across both.
    /// </summary>
    Task<IReadOnlyList<string>> ListFollowingActorIdsAsync(HttpRequest request, Guid userId, int limit, int skip = 0, CancellationToken cancellationToken = default);

    Task<int> CountFollowingAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Whether <paramref name="viewerId"/> is an approved follower of <paramref name="ownerId"/>.</summary>
    Task<bool> IsApprovedFollowerAsync(Guid ownerId, Guid viewerId, CancellationToken cancellationToken = default);

    /// <summary>Whether <paramref name="viewerId"/> is an approved follower of the user called <paramref name="ownerUsername"/>.</summary>
    Task<bool> IsApprovedFollowerAsync(string ownerUsername, Guid viewerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a remote server's Accept or Reject of a Follow we sent. Only the followed actor can answer,
    /// and the answer is matched to the Follow by its id, falling back to the pair of accounts unless
    /// <paramref name="onlyNamed"/> (for an answer that arrived before, which can be about a Follow since replaced).
    /// </summary>
    Task<bool> ApplyResponseAsync(Guid localUserId, string actorUri, string? followActivityId, bool accepted, bool onlyNamed = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Queues the Follow of pending follows made before <paramref name="before"/> that have none, under its original id.
    /// They were saved apart from their Follow once. Returns how many. The default (for test doubles) finds none.
    /// </summary>
    Task<int> AskUnsentAsync(DateTimeOffset before, CancellationToken cancellationToken = default) => Task.FromResult(0);
}

public static class FollowAudience
{
    /// <summary>Whether a viewer sees someone's posts as their owner, an approved follower, or anyone.</summary>
    public static async Task<PostAudience> AudienceAsync(this IFollows follows, Guid ownerId, Guid? viewerId, CancellationToken cancellationToken = default)
        => viewerId is not { } viewer ? PostAudience.Anyone
            : viewer == ownerId ? PostAudience.Owner
            : await follows.IsApprovedFollowerAsync(ownerId, viewer, cancellationToken) ? PostAudience.Follower
            : PostAudience.Anyone;

    public static async Task<PostAudience> AudienceAsync(this IFollows follows, string ownerUsername, AuthUser? viewer, CancellationToken cancellationToken = default)
        => viewer is null ? PostAudience.Anyone
            : string.Equals(viewer.Username, ownerUsername, StringComparison.OrdinalIgnoreCase) ? PostAudience.Owner
            : await follows.IsApprovedFollowerAsync(ownerUsername, viewer.Id, cancellationToken) ? PostAudience.Follower
            : PostAudience.Anyone;
}

public sealed class Follows(
    AppDbContext db,
    IRemoteActors remoteActors,
    IActivityPubService activityPub,
    IActivityRepository activities,
    PublicUrls urls) : IFollows
{
    public async Task<FollowTarget?> ResolveAsync(string query, HttpRequest request, CancellationToken cancellationToken = default)
    {
        var target = await FindTargetAsync(query, request, cancellationToken);
        await CustomEmojis.AttachAsync(db, [target?.Local, target?.Remote], cancellationToken);
        return target;
    }

    private async Task<FollowTarget?> FindTargetAsync(string query, HttpRequest request, CancellationToken cancellationToken)
    {
        var text = query.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        // Accounts on a suspended server can't be looked up or followed, as on Mastodon.
        var host = Uri.TryCreate(text, UriKind.Absolute, out var given) ? given.Host : text.TrimStart('@').Split('@') is [_, var server] ? server : null;
        if (host is not null && await DomainBlocks.IsSuspendedAsync(db, host, cancellationToken))
        {
            return null;
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp))
        {
            if (urls.IsLocalHost(url.Authority, request) || urls.IsLocalHost(url.Host, request))
            {
                var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var name = segments switch
                {
                    ["users", var u] => u,
                    [var at] when at.StartsWith('@') => at[1..],
                    _ => null
                };
                return name is null ? null : await LocalAsync(name, cancellationToken);
            }

            var actor = await remoteActors.GetAsync(url.ToString(), refresh: false, cancellationToken);
            return actor is null ? null : new FollowTarget(null, actor);
        }

        var parts = text.TrimStart('@').Split('@');
        if (parts.Length == 1 || (parts.Length == 2 && urls.IsLocalHost(parts[1], request)))
        {
            return await LocalAsync(parts[0], cancellationToken);
        }

        if (parts.Length != 2)
        {
            return null;
        }

        var remote = await remoteActors.ResolveHandleAsync(parts[0], parts[1], cancellationToken);
        return remote is null ? null : new FollowTarget(null, remote);
    }

    public async Task<FollowState> StateAsync(Guid viewerId, FollowTarget target, CancellationToken cancellationToken = default)
    {
        if (target.Local is { } local)
        {
            var request = await db.FollowRequests.AsNoTracking()
                .FirstOrDefaultAsync(x => x.LocalUserId == local.Id && x.FollowerUserId == viewerId && !x.Rejected, cancellationToken);
            return request is null ? FollowState.None : request.Approved ? FollowState.Following : FollowState.Pending;
        }

        var follow = await db.RemoteFollows.AsNoTracking()
            .FirstOrDefaultAsync(x => x.LocalUserId == viewerId && x.RemoteActorId == target.Remote!.Id, cancellationToken);
        return follow is null ? FollowState.None : follow.State == RemoteFollowState.Accepted ? FollowState.Following : FollowState.Pending;
    }

    public async Task<FollowState> FollowAsync(HttpRequest request, LocalUser viewer, FollowTarget target, CancellationToken cancellationToken = default)
    {
        if (target.Local is { } local)
        {
            if (local.Id == viewer.Id)
            {
                throw new InvalidOperationException("You can't follow yourself.");
            }

            var existing = await db.FollowRequests.FirstOrDefaultAsync(x => x.LocalUserId == local.Id && x.FollowerUserId == viewer.Id, cancellationToken);
            if (existing is null)
            {
                existing = new FollowRequest
                {
                    LocalUserId = local.Id,
                    FollowerUserId = viewer.Id,
                    RemoteActorId = urls.Absolute(request, $"/users/{viewer.Username}"),
                    RemoteInbox = string.Empty,
                    ActivityId = $"local-follow:{Guid.NewGuid():N}"
                };
                db.FollowRequests.Add(existing);
            }
            else if (!existing.Rejected)
            {
                return existing.Approved ? FollowState.Following : FollowState.Pending;
            }

            // A new request, or asking again after being declined.
            existing.Rejected = false;
            existing.RejectedUtc = null;
            existing.RejectionReason = null;
            existing.Approved = local.AutoApproveFollows;
            existing.ApprovedUtc = local.AutoApproveFollows ? DateTimeOffset.UtcNow : null;
            existing.CreatedUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return existing.Approved ? FollowState.Following : FollowState.Pending;
        }

        var actor = target.Remote!;
        if (await db.RemoteFollows.FirstOrDefaultAsync(x => x.LocalUserId == viewer.Id && x.RemoteActorId == actor.Id, cancellationToken) is { } known)
        {
            return StateOf(known);
        }

        try
        {
            return await AskAsync(request, viewer, actor, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsDuplicate())
        {
            // Followed at the same moment by another request, which sends the Follow.
            var other = await db.RemoteFollows.AsNoTracking().FirstOrDefaultAsync(x => x.LocalUserId == viewer.Id && x.RemoteActor!.Uri == actor.Uri, cancellationToken);
            return other is null ? FollowState.Pending : StateOf(other);
        }
    }

    private static FollowState StateOf(RemoteFollow follow) => follow.State == RemoteFollowState.Accepted ? FollowState.Following : FollowState.Pending;

    // The follow and its Follow are saved together, so there's never one without the other.
    private async Task<FollowState> AskAsync(HttpRequest request, LocalUser viewer, RemoteActor target, CancellationToken cancellationToken)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        var actor = await HoldAsync(target, cancellationToken);
        var follow = new RemoteFollow
        {
            LocalUserId = viewer.Id,
            RemoteActorId = actor.Id,
            FollowActivityId = $"{urls.Absolute(request, $"/users/{viewer.Username}")}#follows/{Guid.NewGuid():N}"
        };
        var activity = new FederatedActivity
        {
            ActivityId = follow.FollowActivityId,
            Username = viewer.Username,
            Type = "Follow",
            PayloadJson = JsonSerializer.Serialize(activityPub.BuildFollowActivity(request, viewer, actor.Uri, follow.FollowActivityId)),
            Direction = ActivityDirection.Outbound,
            DestinationInbox = actor.Inbox,
            ObjectKey = follow.ObjectKey(),
            RecipientActorId = actor.Uri
        };
        db.RemoteFollows.Add(follow);
        activities.QueueOutbound(activity);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }
        catch
        {
            db.Entry(follow).State = EntityState.Detached;
            db.Entry(activity).State = EntityState.Detached;
            throw;
        }

        return FollowState.Pending;
    }

    // The actor as it's stored now, held until the transaction ends: it can be given a new id at any moment, or its row
    // replaced by the one of an older id (see RemoteActorIds).
    private async Task<RemoteActor> HoldAsync(RemoteActor actor, CancellationToken cancellationToken, bool alone = false)
    {
        for (var tries = 0; tries < 3; tries++)
        {
            if (await RemoteActorIds.HoldActorAsync(db, actor.Id, cancellationToken, alone) is { } held)
            {
                return held;
            }

            if (await db.RemoteActors.AsNoTracking().FirstOrDefaultAsync(x => x.Uri == actor.Uri, cancellationToken) is not { } current)
            {
                break;
            }

            actor = current;
        }

        return actor;
    }

    private async Task<IDbContextTransaction?> BeginAsync(CancellationToken cancellationToken)
        => db.Database.IsNpgsql() && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;

    private static Task CommitAsync(IDbContextTransaction? transaction, CancellationToken cancellationToken)
        => transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

    public async Task UnfollowAsync(HttpRequest request, LocalUser viewer, FollowTarget target, CancellationToken cancellationToken = default)
    {
        if (target.Local is { } local)
        {
            var existing = await db.FollowRequests.FirstOrDefaultAsync(x => x.LocalUserId == local.Id && x.FollowerUserId == viewer.Id, cancellationToken);
            if (existing is not null)
            {
                db.FollowRequests.Remove(existing);
                await db.SaveChangesAsync(cancellationToken);
            }

            return;
        }

        await using (var transaction = await BeginAsync(cancellationToken))
        {
            // The actor first, then the follow, as everything that holds both does. It's held alone, so the last two to
            // unfollow at the same moment go one after the other, and the second clears what was kept.
            var actor = await HoldAsync(target.Remote!, cancellationToken, alone: true);
            if (await RemoteActorIds.HoldFollowAsync(db, x => x.LocalUserId == viewer.Id && x.RemoteActorId == actor.Id, cancellationToken) is not { } follow)
            {
                return;
            }

            // One that hasn't gone out doesn't any more. The Undo goes all the same: it can have arrived and be recorded as failed.
            await activities.CancelWaitingAsync(follow.ObjectKey(), cancellationToken: cancellationToken);
            var actorUrl = urls.Absolute(request, $"/users/{viewer.Username}");
            activities.QueueOutbound(new FederatedActivity
            {
                ActivityId = follow.UndoActivityId(),
                Username = viewer.Username,
                Type = "Undo",
                PayloadJson = JsonSerializer.Serialize(activityPub.BuildUndoActivity(request, viewer.Username, new
                {
                    id = follow.FollowActivityId,
                    type = "Follow",
                    actor = actorUrl,
                    @object = actor.Uri
                })),
                Direction = ActivityDirection.Outbound,
                DestinationInbox = actor.Inbox,
                ObjectKey = follow.ObjectKey(),
                RecipientActorId = actor.Uri
            });
            db.RemoteFollows.Remove(follow);
            await db.SaveChangesAsync(cancellationToken);
            await RemotePosts.PruneUnfollowedAsync(db, actor.Id, cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }
    }

    public Task<int> AskUnsentAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
        => RemoteActorIds.AskUnsentAsync(db, activityPub, before, cancellationToken);

    public async Task<IReadOnlyList<FollowedAccount>> ListFollowingAsync(Guid viewerId, CancellationToken cancellationToken = default)
    {
        var local = await db.FollowRequests.AsNoTracking()
            .Include(x => x.LocalUser)
            .Where(x => x.FollowerUserId == viewerId && !x.Rejected)
            .ToListAsync(cancellationToken);
        var remote = await db.RemoteFollows.AsNoTracking()
            .Include(x => x.RemoteActor)
            .Where(x => x.LocalUserId == viewerId)
            .ToListAsync(cancellationToken);
        await CustomEmojis.AttachAsync(db, [.. local.Select(x => x.LocalUser), .. remote.Select(x => x.RemoteActor)], cancellationToken);

        return local
            .Where(x => x.LocalUser is not null)
            .Select(x => new FollowedAccount(new FollowTarget(x.LocalUser, null), x.Approved ? FollowState.Following : FollowState.Pending, x.ApprovedUtc ?? x.CreatedUtc))
            .Concat(remote
                .Where(x => x.RemoteActor is not null)
                .Select(x => new FollowedAccount(new FollowTarget(null, x.RemoteActor), x.State == RemoteFollowState.Accepted ? FollowState.Following : FollowState.Pending, x.AcceptedUtc ?? x.CreatedUtc)))
            .OrderByDescending(x => x.Since)
            .ToList();
    }

    public async Task<IReadOnlyList<string>> ListFollowingActorIdsAsync(HttpRequest request, Guid userId, int limit, int skip = 0, CancellationToken cancellationToken = default)
    {
        var localFollows = db.FollowRequests.AsNoTracking().Where(x => x.FollowerUserId == userId && x.Approved && !x.Rejected);
        var localCount = await localFollows.CountAsync(cancellationToken);
        var local = skip >= localCount
            ? []
            : await localFollows
                .OrderBy(x => x.ApprovedUtc).ThenBy(x => x.Id)
                .Select(x => x.LocalUser!.Username)
                .Skip(skip)
                .Take(limit)
                .ToListAsync(cancellationToken);

        // The rest of the page comes from the remote follows, past the ones earlier pages showed.
        var remoteTake = limit - local.Count;
        var remote = remoteTake <= 0
            ? []
            : await db.RemoteFollows.AsNoTracking()
                .Where(x => x.LocalUserId == userId && x.State == RemoteFollowState.Accepted)
                .OrderBy(x => x.AcceptedUtc).ThenBy(x => x.Id)
                .Select(x => x.RemoteActor!.Uri)
                .Skip(Math.Max(0, skip - localCount))
                .Take(remoteTake)
                .ToListAsync(cancellationToken);

        return local.Select(name => urls.Absolute(request, $"/users/{name}")).Concat(remote).ToList();
    }

    public async Task<int> CountFollowingAsync(Guid userId, CancellationToken cancellationToken = default)
        => await db.FollowRequests.CountAsync(x => x.FollowerUserId == userId && x.Approved && !x.Rejected, cancellationToken)
            + await db.RemoteFollows.CountAsync(x => x.LocalUserId == userId && x.State == RemoteFollowState.Accepted, cancellationToken);

    public Task<bool> IsApprovedFollowerAsync(Guid ownerId, Guid viewerId, CancellationToken cancellationToken = default)
        => db.FollowRequests.AnyAsync(x => x.LocalUserId == ownerId && x.FollowerUserId == viewerId && x.Approved && !x.Rejected, cancellationToken);

    public Task<bool> IsApprovedFollowerAsync(string ownerUsername, Guid viewerId, CancellationToken cancellationToken = default)
    {
        var lowered = ownerUsername.ToLowerInvariant();
        return db.FollowRequests.AnyAsync(x => x.LocalUser!.Username.ToLower() == lowered && x.FollowerUserId == viewerId && x.Approved && !x.Rejected, cancellationToken);
    }

    public async Task<bool> ApplyResponseAsync(Guid localUserId, string actorUri, string? followActivityId, bool accepted, bool onlyNamed = false, CancellationToken cancellationToken = default)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        if (await db.RemoteActors.AsNoTracking().FirstOrDefaultAsync(x => x.Uri == actorUri, cancellationToken) is not { } known)
        {
            return false;
        }

        // Held as when unfollowing, which a Reject amounts to.
        var actor = await HoldAsync(known, cancellationToken, alone: !accepted);
        var follow = followActivityId is null
            ? null
            : await RemoteActorIds.HoldFollowAsync(db, x => x.FollowActivityId == followActivityId && x.RemoteActorId == actor.Id, cancellationToken);
        // One brought over from Pixelfed has no id they know.
        follow ??= await RemoteActorIds.HoldFollowAsync(db, x => x.LocalUserId == localUserId && x.RemoteActorId == actor.Id
            && (!onlyNamed || x.FollowActivityId.Contains(RemoteFollow.ImportedId)), cancellationToken);
        if (follow is null)
        {
            return false;
        }

        if (accepted)
        {
            follow.State = RemoteFollowState.Accepted;
            follow.AcceptedUtc ??= DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            db.RemoteFollows.Remove(follow);
            await db.SaveChangesAsync(cancellationToken);
            await RemotePosts.PruneUnfollowedAsync(db, actor.Id, cancellationToken);
        }

        await CommitAsync(transaction, cancellationToken);
        return true;
    }

    private async Task<FollowTarget?> LocalAsync(string username, CancellationToken cancellationToken)
    {
        var lowered = username.ToLowerInvariant();
        var user = await db.LocalUsers.FirstOrDefaultAsync(x => x.Username.ToLower() == lowered, cancellationToken);
        return user is null ? null : new FollowTarget(user, null);
    }
}
