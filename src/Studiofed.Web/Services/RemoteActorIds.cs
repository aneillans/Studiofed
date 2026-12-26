using System.Linq.Expressions;
using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Studiofed.Web.Services;

/// <summary>
/// Moves everything kept about a remote actor to a new id, when their server gives the actor one (a change of software
/// or of address scheme). Unlike a <c>Move</c> it's the same account, so its posts, follows in both directions, likes,
/// comments and blocks all go with it. Where both ids have the same thing, such as a like of one post, one is kept.
/// </summary>
public static class RemoteActorIds
{
    /// <summary>
    /// A context of its own on the same database, so nothing half done is left in the caller's to be saved with
    /// something else, and nothing the caller is working on is lost.
    /// </summary>
    public static AppDbContext NewContext(AppDbContext db) => new((DbContextOptions<AppDbContext>)db.GetService<IDbContextOptions>());

    /// <summary>
    /// The inboxes the actor had before the move, but only those whose deliveries are its server's to redirect. What the
    /// accounts here in <paramref name="Except"/> sent isn't redirected.
    /// </summary>
    public sealed record OldInboxes(string? Inbox, string? SharedInbox, IReadOnlyCollection<string>? Except = null);

    /// <summary>
    /// Gives the row stored as <paramref name="oldUri"/> the id and profile of <paramref name="actor"/>, and moves what
    /// names the actor by id: all of it or, when this throws, none. The row stays the same one, as apps know accounts by
    /// its key. If the new id has a row too, its things are added to this one and it's removed. The caller's context isn't
    /// changed. Follow it with <see cref="MoveLateAsync"/>, given what this returns: null if another request did the move.
    /// <paramref name="configured"/> gives this server's address if the settings do, and <paramref name="relayInboxes"/> are
    /// the relays named in the settings. A handle can have been given to someone else, so unless
    /// <paramref name="addressSays"/>, or the actor has the same key, accounts here that approve followers themselves, or
    /// have to as its server is limited, are asked to approve this one again. That it names the old id as its own proves
    /// nothing, as anyone can.
    /// </summary>
    public static async Task<OldInboxes?> MoveAsync(AppDbContext caller, string oldUri, RemoteActor actor, IActivityPubService activityPub, HttpRequest? configured, IReadOnlyCollection<string> relayInboxes, bool addressSays = true, CancellationToken cancellationToken = default)
    {
        await using var db = NewContext(caller);
        await using var transaction = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;

        // Locked, so a post or follow being saved for either row waits, rather than being removed along with it.
        var newUri = actor.Uri;
        var rows = transaction is null
            ? await db.RemoteActors.Where(x => x.Uri == oldUri || x.Uri == newUri).ToListAsync(cancellationToken)
            : await db.RemoteActors.FromSql($"""SELECT * FROM "RemoteActors" WHERE "Uri" IN ({oldUri}, {newUri}) ORDER BY "Id" FOR UPDATE""").ToListAsync(cancellationToken);
        if (rows.FirstOrDefault(x => x.Uri == oldUri) is not { } row)
        {
            return null;
        }

        var inboxes = new OldInboxes(await TheirsAsync(row.Inbox), await TheirsAsync(row.SharedInbox));

        if (!addressSays && (row.PublicKeyPem is null || row.PublicKeyPem.Trim() != actor.PublicKeyPem?.Trim()))
        {
            // The same as for a new follow: see FederationInboxService.
            var limited = await InboundChecks.IsLimitedAsync(db, newUri, cancellationToken) || await InboundChecks.IsLimitedAsync(db, oldUri, cancellationToken);
            var approvals = await db.FollowRequests.IgnoreQueryFilters().Include(x => x.LocalUser)
                .Where(x => x.FollowerUserId == null && x.RemoteActorId == oldUri && x.Approved && (limited || !x.LocalUser!.AutoApproveFollows))
                .ToListAsync(cancellationToken);
            approvals.ForEach(x => (x.Approved, x.ApprovedUtc) = (false, null));
            inboxes = inboxes with { Except = [.. approvals.Select(x => x.LocalUser!.Username)] };
        }

        // A server can also announce the new id with a Move, which isn't one to somewhere else.
        if (row.MovedToUri == newUri)
        {
            (row.MovedToUri, row.MoveHandledUtc) = (null, null);
        }

        if (rows.FirstOrDefault(x => x.Uri == newUri) is { } other)
        {
            // Nor is one between the two ids, whichever way.
            if (other.MovedToUri == oldUri)
            {
                (other.MovedToUri, other.MoveHandledUtc) = (null, null);
            }

            row.MovedToUri = other.MovedToUri ?? row.MovedToUri;
            row.MoveHandledUtc = other.MoveHandledUtc ?? row.MoveHandledUtc;
            await MergeRowsAsync(db, other, row, cancellationToken);

            // Removing a row takes what still points at it along, so the changes above have to be seen first. Its id is
            // free to use once that's saved.
            db.ChangeTracker.DetectChanges();
            db.RemoteActors.Remove(other);
            await db.SaveChangesAsync(cancellationToken);
        }

        RemoteActors.Copy(actor, row);
        row.Uri = newUri;
        row.OldIdsDueUtc = actor.OldIdsDueUtc;

        // Its posts can have new ids too. Reading its outbox again finds the latest ones: see RemotePosts.TakeNewIdAsync.
        // Reading it can bring on another move, so a server that goes back and forth between ids isn't read each time.
        var now = DateTimeOffset.UtcNow;
        if (row.IdChangedUtc is not { } last || now - last > TimeSpan.FromHours(1))
        {
            row.OutboxFetchedUtc = null;
        }

        row.IdChangedUtc = now;
        if (row.MovedToUri == oldUri || row.MovedToUri == newUri)
        {
            row.MovedToUri = null;
        }

        await MoveMentionsAsync(db, oldUri, row, cancellationToken);
        await MoveUrisAsync(db, oldUri, row, activityPub, configured, cancellationToken);

        // Before the deliveries are read, as each Follow has to be read when it's locked. Suspended accounts ask when
        // they're back: see AskPendingAsync.
        foreach (var follow in await db.RemoteFollows.Include(x => x.LocalUser).Where(x => x.RemoteActorId == row.Id).ToListAsync(cancellationToken))
        {
            await AskAgainAsync(db, follow, row, activityPub, configured, cancellationToken);
        }

        await MoveDeliveriesAsync(db, inboxes, row, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            // Not given up half way, when nobody could tell whether it was done.
            await transaction.CommitAsync(CancellationToken.None);
        }

        return inboxes;

        // An actor can name any inbox as its own, so one on another server is left alone, as is a relay's.
        async Task<string?> TheirsAsync(string? inbox)
            => !string.IsNullOrEmpty(inbox) && InboundChecks.SameOrigin(inbox, oldUri)
                && !relayInboxes.Any(x => string.Equals(x.Trim(), inbox, StringComparison.OrdinalIgnoreCase))
                && !await db.RelaySubscriptions.AnyAsync(x => x.RelayInbox == inbox && x.RelayActorId != oldUri && x.RelayActorId != newUri, cancellationToken)
                ? inbox
                : null;
    }

    /// <summary>
    /// After a move: what names the actor by id, or is sent to its inbox, isn't held back by the lock on its row, so
    /// anything saved with the old ones meanwhile goes too. The move itself is done, whatever comes of this.
    /// </summary>
    public static async Task MoveLateAsync(AppDbContext caller, string oldUri, string newUri, OldInboxes? inboxes, IActivityPubService activityPub, HttpRequest? configured, CancellationToken cancellationToken = default)
    {
        await using var db = NewContext(caller);
        await using var transaction = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == newUri, cancellationToken) is not { } current)
        {
            return;
        }

        await MoveMentionsAsync(db, oldUri, current, cancellationToken);
        await MoveUrisAsync(db, oldUri, current, activityPub, configured, cancellationToken);
        if (inboxes is not null)
        {
            await MoveDeliveriesAsync(db, inboxes, current, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Asks again for the account's follows of actors that got a new id while it was suspended, when nothing
    /// could be sent for it. Saved with the caller's changes.
    /// </summary>
    public static async Task AskPendingAsync(AppDbContext db, LocalUser user, IActivityPubService activityPub, HttpRequest request, CancellationToken cancellationToken = default)
    {
        var follows = await db.RemoteFollows.IgnoreQueryFilters().Include(x => x.RemoteActor)
            .Where(x => x.LocalUserId == user.Id && (x.State == RemoteFollowState.Pending || x.RemoteActor!.IdChangedUtc != null))
            .ToListAsync(cancellationToken);
        foreach (var follow in follows)
        {
            if (!await IsAskedAsync(db, follow, follow.RemoteActor!.Uri, cancellationToken)
                && AddressOf(follow, request) is { } address)
            {
                Ask(db, Another(follow, user), follow, user, follow.RemoteActor!, activityPub, address);
            }
        }
    }

    /// <summary>
    /// Queues the Follow of pending follows made before <paramref name="before"/> that never had one, under its own id.
    /// Accounts suspended here are left for when they're back (<see cref="AskPendingAsync"/>). Returns how many.
    /// </summary>
    public static async Task<int> AskUnsentAsync(AppDbContext db, IActivityPubService activityPub, DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        // Ones from Pixelfed were asked by it.
        var follows = await db.RemoteFollows.AsNoTracking()
            .Where(x => x.State == RemoteFollowState.Pending && x.CreatedUtc < before && x.RemoteActor!.Inbox != ""
                && !x.FollowActivityId.Contains(RemoteFollow.ImportedId)
                && !db.FederatedActivities.Any(a => a.ActivityId == x.FollowActivityId))
            .Select(x => new { x.Id, x.RemoteActorId })
            .ToListAsync(cancellationToken);
        var asked = 0;
        foreach (var found in follows)
        {
            // One at a time, each held while it's asked: it can be withdrawn, or its actor given a new id, meanwhile.
            await using var own = NewContext(db);
            await using var transaction = own.Database.IsNpgsql() ? await own.Database.BeginTransactionAsync(cancellationToken) : null;
            if (await HoldActorAsync(own, found.RemoteActorId, cancellationToken) is not { } actor
                || await HoldFollowAsync(own, x => x.Id == found.Id && x.RemoteActorId == actor.Id && x.State == RemoteFollowState.Pending, cancellationToken) is not { } follow
                || await own.LocalUsers.FirstOrDefaultAsync(x => x.Id == follow.LocalUserId && x.SuspendedUtc == null && x.DeletedUtc == null, cancellationToken) is not { } user
                || AddressOf(follow, null) is not { } address
                || await IsAskedAsync(own, follow, actor.Uri, cancellationToken))
            {
                continue;
            }

            Ask(own, new FederatedActivity { ActivityId = follow.FollowActivityId, Username = user.Username, Type = "Follow", Direction = ActivityDirection.Outbound },
                follow, user, actor, activityPub, address);
            await own.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            asked++;
        }

        return asked;
    }

    /// <summary>
    /// The actor as it's stored now, kept from being given a new id or merged until the transaction ends.
    /// <paramref name="alone"/> also keeps everyone else who holds it out.
    /// </summary>
    public static async Task<RemoteActor?> HoldActorAsync(AppDbContext db, Guid id, CancellationToken cancellationToken, bool alone = false)
        => db.Database.IsNpgsql()
            ? (await (alone
                ? db.RemoteActors.FromSql($"""SELECT * FROM "RemoteActors" WHERE "Id" = {id} FOR UPDATE""")
                : db.RemoteActors.FromSql($"""SELECT * FROM "RemoteActors" WHERE "Id" = {id} FOR SHARE""")).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault()
            : await db.RemoteActors.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    /// <summary>The follow as it's stored now, for the transaction alone until it ends. Hold its actor first.</summary>
    public static async Task<RemoteFollow?> HoldFollowAsync(AppDbContext db, Expression<Func<RemoteFollow, bool>> which, CancellationToken cancellationToken)
    {
        if (db.Database.IsNpgsql())
        {
            var id = await db.RemoteFollows.IgnoreQueryFilters().Where(which).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
            await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "RemoteFollows" WHERE "Id" = {id} FOR UPDATE""", cancellationToken);
        }

        var row = await db.RemoteFollows.IgnoreQueryFilters().FirstOrDefaultAsync(which, cancellationToken);
        if (row is not null && db.Database.IsNpgsql())
        {
            // The caller can have read it before.
            await db.Entry(row).ReloadAsync(cancellationToken);
        }

        return row;
    }

    // Messages still to go, or going now, are kept in order by the two accounts they're between, so they follow a change to either.
    private static async Task RekeyAsync(AppDbContext db, string start, string oldEnd, string newEnd, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var activity in await db.FederatedActivities
            .Where(x => x.Direction == ActivityDirection.Outbound && x.ObjectKey != null && x.ObjectKey.StartsWith(start) && x.ObjectKey.EndsWith(oldEnd)
                && (x.DeliveryStatus == "pending" || x.DeliveryStatus.StartsWith("failed:") || x.ClaimedUntilUtc >= now))
            .ToListAsync(cancellationToken))
        {
            activity.ObjectKey = activity.ObjectKey![..^oldEnd.Length] + newEnd;
        }
    }

    // Whether a Follow for it has been queued or sent that names the actor by this id.
    private static async Task<bool> IsAskedAsync(AppDbContext db, RemoteFollow follow, string actorUri, CancellationToken cancellationToken)
    {
        var (id, again) = (follow.FollowActivityId, $"{follow.FollowActivityId}/again/");
        var asked = await db.FederatedActivities.AsNoTracking()
            .Where(x => x.Direction == ActivityDirection.Outbound && (x.ActivityId == id || x.ActivityId.StartsWith(again)))
            .Select(x => x.PayloadJson)
            .ToListAsync(cancellationToken);
        return asked.Any(x => Names(x, actorUri));

        static bool Names(string payload, string uri)
        {
            using var activity = InboundChecks.ParseObject(payload);
            return activity is not null && InboundChecks.IdOf(activity.RootElement, "object") == uri;
        }
    }

    // Deliveries still to be made to the old inboxes, unless other accounts there use them too.
    private static async Task MoveDeliveriesAsync(AppDbContext db, OldInboxes old, RemoteActor current, CancellationToken cancellationToken)
    {
        await FromToAsync(old.Inbox, current.Inbox);
        await FromToAsync(old.SharedInbox, current.SharedInbox ?? current.Inbox);

        async Task FromToAsync(string? from, string to)
        {
            if (string.IsNullOrEmpty(from) || from == to
                || await db.RemoteActors.AnyAsync(x => (x.Inbox == from || x.SharedInbox == from) && x.Id != current.Id, cancellationToken))
            {
                return;
            }

            var except = old.Except ?? [];
            var waiting = await db.FederatedActivities
                .Where(x => x.Direction == ActivityDirection.Outbound && x.DestinationInbox == from && !except.Contains(x.Username)
                    && (x.DeliveryStatus == "pending" || x.DeliveryStatus.StartsWith("failed:")))
                .ToListAsync(cancellationToken);
            foreach (var activity in waiting)
            {
                activity.DestinationInbox = to;
                // A relay's are kept in order by its inbox, also once it's been unsubscribed from.
                activity.ObjectKey = activity.ObjectKey == RelayFollows.KeyOf(from) ? RelayFollows.KeyOf(to) : activity.ObjectKey;
            }
        }
    }

    // This server's address as the follow gave it, whatever address the request being served came to.
    private static HttpRequest? AddressOf(RemoteFollow follow, HttpRequest? otherwise)
        => Uri.TryCreate(follow.FollowActivityId, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? Accounts.RequestFor(uri.GetLeftPart(UriPartial.Authority))
            : otherwise;

    // Every follow is asked again of the new id, also one that was accepted: a server that gave out new ids may not have
    // kept its followers. It keeps its state, and its own id, which an answer names.
    private static async Task AskAgainAsync(AppDbContext db, RemoteFollow follow, RemoteActor current, IActivityPubService activityPub, HttpRequest? configured, CancellationToken cancellationToken)
    {
        if (follow.LocalUser is not { SuspendedUtc: null, DeletedUtc: null } user
            || await IsAskedAsync(db, follow, current.Uri, cancellationToken)
            || AddressOf(follow, configured) is not { } address)
        {
            return;
        }

        // Locked, so a delivery worker doesn't take it now. One already taken is on its way to the old inbox, so it's left
        // to finish and another is queued.
        var id = follow.FollowActivityId;
        var queued = db.Database.IsNpgsql()
            ? (await db.FederatedActivities.FromSql($"""SELECT * FROM "FederatedActivities" WHERE "ActivityId" = {id} FOR UPDATE""").ToListAsync(cancellationToken)).FirstOrDefault()
            : await db.FederatedActivities.FirstOrDefaultAsync(x => x.ActivityId == id, cancellationToken);
        if (queued is null || queued.DeliveryStatus == "delivered" || queued.ClaimedUntilUtc > DateTimeOffset.UtcNow)
        {
            queued = Another(follow, user);
        }

        Ask(db, queued, follow, user, current, activityPub, address);
    }

    private static FederatedActivity Another(RemoteFollow follow, LocalUser user) => new()
    {
        ActivityId = $"{follow.FollowActivityId}/again/{Guid.NewGuid():N}",
        Username = user.Username,
        Type = "Follow",
        Direction = ActivityDirection.Outbound
    };

    private static void Ask(AppDbContext db, FederatedActivity queued, RemoteFollow follow, LocalUser user, RemoteActor actor, IActivityPubService activityPub, HttpRequest address)
    {
        if (db.Entry(queued).State == EntityState.Detached)
        {
            db.FederatedActivities.Add(queued);
        }

        queued.PayloadJson = JsonSerializer.Serialize(activityPub.BuildFollowActivity(address, user, actor.Uri, follow.FollowActivityId));
        queued.DestinationInbox = actor.Inbox;
        queued.ObjectKey = follow.ObjectKey();
        queued.DeliveryStatus = "pending";
        queued.DeliveryAttempts = 0;
        queued.NextRetryUtc = null;
    }

    // What refers to the row of the new id goes to the one that's kept. Accounts suspended here keep theirs too, for when
    // they're back.
    private static async Task MergeRowsAsync(AppDbContext db, RemoteActor from, RemoteActor to, CancellationToken cancellationToken)
    {
        foreach (var post in await db.RemotePosts.IgnoreQueryFilters().Where(x => x.RemoteActorId == from.Id).ToListAsync(cancellationToken))
        {
            post.RemoteActorId = to.Id;
        }

        var follows = await db.RemoteFollows.IgnoreQueryFilters().Where(x => x.RemoteActorId == from.Id || x.RemoteActorId == to.Id).ToListAsync(cancellationToken);
        foreach (var follow in follows.Where(x => x.RemoteActorId == from.Id).ToList())
        {
            var same = follows.FirstOrDefault(x => x.RemoteActorId == to.Id && x.LocalUserId == follow.LocalUserId);
            if (same is null)
            {
                follow.RemoteActorId = to.Id;
                continue;
            }

            // The one made under the new id is the one its server knows, unless only the other was accepted.
            if (follow.State == RemoteFollowState.Accepted || same.State != RemoteFollowState.Accepted)
            {
                (same.State, same.AcceptedUtc, same.FollowActivityId) = (follow.State, follow.AcceptedUtc, follow.FollowActivityId);
            }

            db.RemoteFollows.Remove(follow);
        }

        await RekeyAsync(db, "follow:", RemoteFollow.KeyEnd(from.Id), RemoteFollow.KeyEnd(to.Id), cancellationToken);

        var boosts = await db.RemoteBoosts.IgnoreQueryFilters().Where(x => x.BoosterId == from.Id || x.BoosterId == to.Id).ToListAsync(cancellationToken);
        var boosted = boosts.Where(x => x.BoosterId == to.Id).Select(x => x.RemotePostId).ToHashSet();
        foreach (var boost in boosts.Where(x => x.BoosterId == from.Id).ToList())
        {
            if (boosted.Add(boost.RemotePostId))
            {
                boost.BoosterId = to.Id;
            }
            else
            {
                db.RemoteBoosts.Remove(boost);
            }
        }
    }

    // What names the actor by id.
    private static async Task MoveUrisAsync(AppDbContext db, string old, RemoteActor current, IActivityPubService activityPub, HttpRequest? configured, CancellationToken cancellationToken)
    {
        var uri = current.Uri;

        var requests = await db.FollowRequests.IgnoreQueryFilters().Include(x => x.LocalUser)
            .Where(x => x.FollowerUserId == null && (x.RemoteActorId == old || x.RemoteActorId == uri))
            .ToListAsync(cancellationToken);
        foreach (var request in requests.Where(x => x.RemoteActorId == old).ToList())
        {
            var same = requests.FirstOrDefault(x => x.RemoteActorId == uri && x.LocalUserId == request.LocalUserId);
            if (same is null)
            {
                request.RemoteActorId = uri;
                request.RemoteInbox = current.Inbox;
                continue;
            }

            // An approval carries over, unless they've been turned down since. Without Federation:PublicBaseUrl it's left for
            // the account to answer again, as nothing here says for sure which address was followed.
            if (request.Approved && !request.Rejected && !same.Approved && !same.Rejected
                && await AcceptAsync(db, same, activityPub, configured, cancellationToken))
            {
                (same.Approved, same.ApprovedUtc) = (true, request.ApprovedUtc);
            }

            db.FollowRequests.Remove(request);
        }

        await RekeyAsync(db, "follower:", FollowRequest.KeyEnd(old), FollowRequest.KeyEnd(uri), cancellationToken);

        var likes = await db.LikeActivities.IgnoreQueryFilters().Where(x => x.RemoteActorId == old || x.RemoteActorId == uri).ToListAsync(cancellationToken);
        var liked = likes.Where(x => x.RemoteActorId == uri).Select(x => x.PostId).ToHashSet();
        foreach (var like in likes.Where(x => x.RemoteActorId == old).ToList())
        {
            if (liked.Add(like.PostId))
            {
                like.RemoteActorId = uri;
            }
            else
            {
                db.LikeActivities.Remove(like);
            }
        }

        var shares = await db.AnnounceActivities.IgnoreQueryFilters().Where(x => x.RemoteActorId == old || x.RemoteActorId == uri).ToListAsync(cancellationToken);
        var shared = shares.Where(x => x.RemoteActorId == uri).Select(x => x.PostId).ToHashSet();
        foreach (var share in shares.Where(x => x.RemoteActorId == old).ToList())
        {
            if (shared.Add(share.PostId))
            {
                share.RemoteActorId = uri;
            }
            else
            {
                db.AnnounceActivities.Remove(share);
            }
        }

        foreach (var comment in await db.Comments.IgnoreQueryFilters().Where(x => x.RemoteActorId == old).ToListAsync(cancellationToken))
        {
            comment.RemoteActorId = uri;
        }

        var blocks = await db.BlockedUsers.Where(x => x.RemoteActorId == old || x.RemoteActorId == uri).ToListAsync(cancellationToken);
        if (blocks.FirstOrDefault(x => x.RemoteActorId == old) is { } block)
        {
            if (blocks.FirstOrDefault(x => x.RemoteActorId == uri) is { } other)
            {
                // One account now: whichever says more applies.
                if (other.ShadowSilence && !block.ShadowSilence)
                {
                    (other.ShadowSilence, other.Reason) = (false, block.Reason);
                }

                db.BlockedUsers.Remove(block);
            }
            else
            {
                block.RemoteActorId = uri;
            }
        }

        foreach (var report in await db.ModerationReports.Where(x => x.TargetActorId == old).ToListAsync(cancellationToken))
        {
            report.TargetActorId = uri;
        }

        var relays = await db.RelaySubscriptions.Where(x => x.RelayActorId == old || x.RelayActorId == uri).ToListAsync(cancellationToken);
        if (relays.FirstOrDefault(x => x.RelayActorId == old) is { } relay)
        {
            if (relays.FirstOrDefault(x => x.RelayActorId == uri) is { } kept)
            {
                // Whichever we follow is the one that counts, an accepted Follow before one still waiting.
                if (relay.FollowActivityId is not null && (kept.FollowActivityId is null || (relay.Approved && !kept.Approved)))
                {
                    (kept.Approved, kept.FollowActivityId) = (relay.Approved, relay.FollowActivityId);
                }

                await RekeyAsync(db, "", RelayFollows.KeyOf(relay.RelayInbox), RelayFollows.KeyOf(kept.RelayInbox), cancellationToken);
                db.RelaySubscriptions.Remove(relay);
            }
            else
            {
                await RekeyAsync(db, "", RelayFollows.KeyOf(relay.RelayInbox), RelayFollows.KeyOf(current.SharedInbox ?? current.Inbox), cancellationToken);
                relay.RelayActorId = uri;
                relay.RelayInbox = current.SharedInbox ?? current.Inbox;
            }
        }

        // Accounts here that moved to the actor, or name it as another of theirs.
        foreach (var user in await db.LocalUsers.IgnoreQueryFilters().Where(x => x.MovedToUri == old || x.AlsoKnownAs.Contains(old)).ToListAsync(cancellationToken))
        {
            user.MovedToUri = user.MovedToUri == old ? uri : user.MovedToUri;
            user.AlsoKnownAs = user.AlsoKnownAs.Select(x => x == old ? uri : x).Distinct(StringComparer.Ordinal).ToList();
        }

        foreach (var actor in (await db.RemoteActors.Where(x => x.MovedToUri == old).ToListAsync(cancellationToken)).Where(x => x.MovedToUri == old))
        {
            actor.MovedToUri = actor.Uri == uri ? null : uri;
        }
    }

    // The Follow sent under the new id hasn't been answered yet. False when the settings don't give this server's address.
    private static async Task<bool> AcceptAsync(AppDbContext db, FollowRequest follow, IActivityPubService activityPub, HttpRequest? configured, CancellationToken cancellationToken)
    {
        var id = follow.ResponseActivityId("accept");
        if (follow.LocalUser is not { } user || configured is null)
        {
            return false;
        }

        if (await db.FederatedActivities.AnyAsync(x => x.ActivityId == id, cancellationToken))
        {
            return true;
        }

        db.FederatedActivities.Add(new FederatedActivity
        {
            ActivityId = id,
            Username = user.Username,
            Type = "Accept",
            PayloadJson = JsonSerializer.Serialize(activityPub.BuildAcceptFollowActivity(configured, user, follow.RemoteActorId, follow.ActivityId)),
            Direction = ActivityDirection.Outbound,
            DestinationInbox = follow.RemoteInbox,
            ObjectKey = follow.ObjectKey()
        });
        return true;
    }

    // A mention keeps the inbox that edits and the deletion of a post are sent to.
    private static async Task MoveMentionsAsync(AppDbContext db, string old, RemoteActor current, CancellationToken cancellationToken)
    {
        List<ImagePost> posts;
        List<RemotePost> remotePosts;
        List<Comment> comments;
        List<LocalUser> users;
        List<RemoteActor> actors;
        if (db.Database.IsNpgsql())
        {
            // Locked as they're read, so an edit made meanwhile isn't undone by the older list.
            var mention = JsonSerializer.Serialize(new[] { new { Uri = old } });
            posts = await db.ImagePosts.FromSql($"""SELECT * FROM "ImagePosts" WHERE "Mentions" @> {mention}::jsonb FOR UPDATE""").IgnoreQueryFilters().ToListAsync(cancellationToken);
            remotePosts = await db.RemotePosts.FromSql($"""SELECT * FROM "RemotePosts" WHERE "Mentions" @> {mention}::jsonb FOR UPDATE""").IgnoreQueryFilters().ToListAsync(cancellationToken);
            comments = await db.Comments.FromSql($"""SELECT * FROM "Comments" WHERE "Mentions" @> {mention}::jsonb FOR UPDATE""").IgnoreQueryFilters().ToListAsync(cancellationToken);
            users = await db.LocalUsers.FromSql($"""SELECT * FROM "LocalUsers" WHERE "SummaryMentions" @> {mention}::jsonb FOR UPDATE""").IgnoreQueryFilters().ToListAsync(cancellationToken);
            actors = await db.RemoteActors.FromSql($"""SELECT * FROM "RemoteActors" WHERE "SummaryMentions" @> {mention}::jsonb FOR UPDATE""").ToListAsync(cancellationToken);
        }
        else
        {
            // Other providers (tests) can't look inside the JSON.
            posts = await db.ImagePosts.IgnoreQueryFilters().ToListAsync(cancellationToken);
            remotePosts = await db.RemotePosts.IgnoreQueryFilters().ToListAsync(cancellationToken);
            comments = await db.Comments.IgnoreQueryFilters().ToListAsync(cancellationToken);
            users = await db.LocalUsers.IgnoreQueryFilters().ToListAsync(cancellationToken);
            actors = await db.RemoteActors.ToListAsync(cancellationToken);
        }

        posts.ForEach(x => x.Mentions = Moved(x.Mentions));
        remotePosts.ForEach(x => x.Mentions = Moved(x.Mentions));
        comments.ForEach(x => x.Mentions = Moved(x.Mentions));
        users.ForEach(x => x.SummaryMentions = Moved(x.SummaryMentions));
        actors.ForEach(x => x.SummaryMentions = Moved(x.SummaryMentions));

        List<PostMention> Moved(List<PostMention> mentions)
            => mentions.Select(x => x.Uri == old
                ? x with { Uri = current.Uri, Url = current.ProfileUrl ?? current.Uri, Inbox = x.Inbox is null ? null : current.Inbox }
                : x).ToList();
    }
}
