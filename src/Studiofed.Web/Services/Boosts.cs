using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

/// <summary>
/// Boosts (ActivityPub Announce) arriving from other servers. A boost of a post here counts towards its shares. A
/// boost of a remote post by an account someone here follows puts that post in their followers' feeds: the post is
/// fetched from its own server and kept while the boost lasts.
/// </summary>
public interface IBoosts
{
    /// <summary>
    /// Applies an Announce, an Undo of one, or a Delete of an account. The caller has checked the signer is the actor;
    /// anything else is ignored.
    /// </summary>
    Task HandleAsync(HttpRequest request, JsonElement activity, CancellationToken cancellationToken = default);
}

public sealed class Boosts(AppDbContext db, IRemotePosts remotePosts, PublicUrls urls) : IBoosts
{
    public async Task HandleAsync(HttpRequest request, JsonElement activity, CancellationToken cancellationToken = default)
    {
        var actor = InboundChecks.IdOf(activity, "actor");
        if (actor is null)
        {
            return;
        }

        switch (InboundChecks.Text(activity, "type"))
        {
            case "Announce" when !await InboundChecks.IsBlockedAsync(db, actor, cancellationToken):
                await AnnounceAsync(request, actor, activity, cancellationToken);
                break;
            case "Undo":
                await UndoAsync(request, actor, activity, cancellationToken);
                break;
            case "Delete" when InboundChecks.IdOf(activity, "object") == actor:
                await ForgetAsync(actor, cancellationToken);
                break;
        }
    }

    private async Task AnnounceAsync(HttpRequest request, string actor, JsonElement activity, CancellationToken cancellationToken)
    {
        var activityId = InboundChecks.Text(activity, "id");
        var objectId = InboundChecks.IdOf(activity, "object");
        if (objectId is null || activityId is null || activityId.Length > 2048 || !InboundChecks.SameOrigin(activityId, actor))
        {
            return;
        }

        var boostedUtc = InboundChecks.TimeOr(activity, "published", DateTimeOffset.UtcNow);

        if (await InboundChecks.LocalPostIdAsync(db, urls, objectId, request, cancellationToken) is { } postId)
        {
            // Only posts anyone may open can be boosted.
            var post = await db.ImagePosts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == postId, cancellationToken);
            if (post is null || !post.Visibility.IsLinkReadable()
                || await db.AnnounceActivities.AnyAsync(x => x.ActivityId == activityId || (x.PostId == postId && x.RemoteActorId == actor), cancellationToken))
            {
                return;
            }

            db.AnnounceActivities.Add(new AnnounceActivity { PostId = postId, RemoteActorId = actor, ActivityId = activityId, CreatedUtc = boostedUtc });
            await SaveIgnoringDuplicateAsync(cancellationToken);
            return;
        }

        // A remote post matters only to the booster's followers here.
        var booster = await db.RemoteActors.AsNoTracking().FirstOrDefaultAsync(x => x.Uri == actor, cancellationToken);
        if (booster is null
            || !await db.RemoteFollows.AnyAsync(x => x.RemoteActorId == booster.Id && x.State == RemoteFollowState.Accepted, cancellationToken)
            || await db.RemoteBoosts.AnyAsync(x => x.ActivityId == activityId, cancellationToken))
        {
            return;
        }

        var boosted = await remotePosts.KeepBoostedAsync(objectId, cancellationToken);
        if (boosted is null || boosted.Visibility == RemotePostVisibility.FollowersOnly
            || await db.RemoteBoosts.AnyAsync(x => x.RemotePostId == boosted.Id && x.BoosterId == booster.Id, cancellationToken))
        {
            return;
        }

        try
        {
            await SaveAsync(booster.Id);
        }
        catch (DbUpdateException)
        {
            // The booster's two rows, from before and after their server gave them a new id, can have been made one just
            // then: see RemoteActorIds.MoveAsync. The boost goes on the row that stayed.
            db.ChangeTracker.Clear();
            if (await db.RemoteActors.AnyAsync(x => x.Id == booster.Id, cancellationToken)
                || await db.RemoteActors.AsNoTracking().FirstOrDefaultAsync(x => x.Uri == actor, cancellationToken) is not { } stayed)
            {
                throw;
            }

            await SaveAsync(stayed.Id);
        }

        Task SaveAsync(Guid boosterId)
        {
            db.RemoteBoosts.Add(new RemoteBoost { RemotePostId = boosted.Id, BoosterId = boosterId, ActivityId = activityId, BoostedUtc = boostedUtc });
            return SaveIgnoringDuplicateAsync(cancellationToken);
        }
    }

    // The Undo names the Announce by id, or embeds it; either way only the actor's own boosts are removed.
    private async Task UndoAsync(HttpRequest request, string actor, JsonElement activity, CancellationToken cancellationToken)
    {
        if (!activity.TryGetProperty("object", out var undone))
        {
            return;
        }

        var undoneId = undone.ValueKind == JsonValueKind.String ? undone.GetString() : InboundChecks.Text(undone, "id");
        var target = undone.ValueKind == JsonValueKind.Object && InboundChecks.Text(undone, "type") == "Announce"
            ? InboundChecks.IdOf(undone, "object")
            : null;
        if (undoneId is null && target is null)
        {
            return;
        }

        var localPostId = await InboundChecks.LocalPostIdAsync(db, urls, target, request, cancellationToken);
        var shares = await db.AnnounceActivities
            .Where(x => x.RemoteActorId == actor && (x.ActivityId == undoneId || (localPostId != null && x.PostId == localPostId)))
            .ToListAsync(cancellationToken);
        var boosts = await db.RemoteBoosts
            .Where(x => x.Booster!.Uri == actor && (x.ActivityId == undoneId || (target != null && x.RemotePost!.Uri == target)))
            .ToListAsync(cancellationToken);
        if (shares.Count + boosts.Count == 0)
        {
            return;
        }

        db.AnnounceActivities.RemoveRange(shares);
        db.RemoteBoosts.RemoveRange(boosts);
        await db.SaveChangesAsync(cancellationToken);
        await RemotePosts.DropUnkeptAsync(db, [.. boosts.Select(x => x.RemotePostId)], cancellationToken);
    }

    // The account was deleted: its shares of posts here and its boosts go.
    private async Task ForgetAsync(string actor, CancellationToken cancellationToken)
    {
        var shares = await db.AnnounceActivities.Where(x => x.RemoteActorId == actor).ToListAsync(cancellationToken);
        var boosts = await db.RemoteBoosts.Where(x => x.Booster!.Uri == actor).ToListAsync(cancellationToken);
        if (shares.Count + boosts.Count == 0)
        {
            return;
        }

        db.AnnounceActivities.RemoveRange(shares);
        db.RemoteBoosts.RemoveRange(boosts);
        await db.SaveChangesAsync(cancellationToken);
        await RemotePosts.DropUnkeptAsync(db, [.. boosts.Select(x => x.RemotePostId)], cancellationToken);
    }

    // The same boost arrived through another inbox at the same moment; the other copy won. Any other failure is reported,
    // so the sender tries again.
    private async Task SaveIgnoringDuplicateAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsDuplicate() || ex.IsUnstorable())
        {
            db.ChangeTracker.Clear();
        }
    }
}
