using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

/// <summary>
/// Keeps posts from remote accounts that local users follow: stores them from Create, applies Update and Delete,
/// and drops them once nobody here follows the author. Posts those accounts boost are kept too, while the boost lasts
/// (see <see cref="Boosts"/>).
/// </summary>
public interface IRemotePosts
{
    /// <summary>
    /// Applies a Create, Update or Delete delivered to an inbox; anything else, or anything not from a followed
    /// account, is ignored. <paramref name="forwardedByRelay"/> means a relay brought it: a relay's own Announce of
    /// a post, or someone else's activity under the relay's signature. Nothing it carries is trusted as sent: a post
    /// is fetched from its own server and kept for the federated timeline, an edit is fetched again, and a deletion
    /// only counts once the post's own server says it's gone.
    /// </summary>
    Task HandleAsync(JsonElement activity, bool forwardedByRelay, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes relayed posts older than <paramref name="retentionDays"/> that nothing else keeps; returns how many.
    /// 0 keeps them all.
    /// </summary>
    Task<int> PruneRelayedAsync(int retentionDays, CancellationToken cancellationToken = default);

    /// <summary>
    /// The post a followed account boosted: the stored copy, or fetched from its own server and stored. Null when it
    /// can't be fetched, or isn't a public or unlisted photo post by an account and server that aren't blocked.
    /// </summary>
    Task<RemotePost?> KeepBoostedAsync(string objectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches one post from its own server and keeps it, as a relay delivery would (public posts, marked relayed) or,
    /// for a followed author, as their Create would. Unlike the inbox paths it says why a post wasn't kept, so
    /// operators can check a post that went missing. <paramref name="dryRun"/> fetches and parses without saving.
    /// </summary>
    Task<FetchPostResult> FetchAsync(string objectId, bool dryRun, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches a stored post from its own server again and applies it as an edit, for posts stored before something
    /// new was kept from them, or stored wrong. One its server says is gone, or that's no longer a photo post it can
    /// show, is removed; one that can't be fetched is left as it is.
    /// </summary>
    Task<RefreshPostResult> RefreshAsync(string objectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the outboxes of up to <paramref name="maxActors"/> followed accounts not read yet and keeps their recent
    /// photo posts, so following someone shows more than what they post next. Returns how many accounts it read.
    /// </summary>
    Task<int> BackfillAsync(int maxActors = 5, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks again the media an edit brought that couldn't be checked for being a GIF then, and shows it, or removes the
    /// post if it's known now to have nothing to show. Returns how many posts were due.
    /// </summary>
    Task<int> CheckMediaAsync(int max = 10, CancellationToken cancellationToken = default);
}

public sealed class RemotePosts(
    AppDbContext db,
    IRemoteActors remoteActors,
    IOptions<FederationOptions> options,
    ILogger<RemotePosts> logger,
    IRemoteGifs? remoteGifs = null) : IRemotePosts
{
    /// <summary>How many of a post's MP4s are checked for being GIFs; each check reads the start of the file.</summary>
    public const int MaxGifChecks = 4;

    /// <summary>A post can carry this many attachments at most here; the rest are dropped.</summary>
    public const int MaxMedia = 50;

    /// <summary>How many of an account's latest activities are looked at when they're first followed.</summary>
    public const int BackfillItems = 20;

    /// <summary>Outbox pages read at most when backfilling one account.</summary>
    public const int BackfillPages = 4;

    /// <summary>How often media that couldn't be checked after an edit is tried again, over about a day and a half.</summary>
    public const int MaxMediaChecks = 8;

    // About as long as servers send something again for. An address that never answers can't tell anything after all.
    private static readonly TimeSpan UndecidedFor = TimeSpan.FromDays(3);

    private static readonly TimeSpan FirstMediaCheck = TimeSpan.FromMinutes(10);

    private const int MaxContentLength = 20_000;
    private const int MaxTags = 20;

    private static readonly HashSet<string> PublicAddresses = new(StringComparer.Ordinal)
    {
        "https://www.w3.org/ns/activitystreams#Public",
        "as:Public",
        "Public"
    };

    public async Task HandleAsync(JsonElement activity, bool forwardedByRelay, CancellationToken cancellationToken = default)
    {
        var type = Text(activity, "type");
        var actor = IdOf(activity, "actor");
        if (forwardedByRelay)
        {
            await HandleRelayedAsync(type, actor, IdOf(activity, "object"), cancellationToken);
            return;
        }

        if (type is not ("Create" or "Update" or "Delete") || actor is null)
        {
            return;
        }

        switch (type)
        {
            case "Create":
                await CreateAsync(actor, activity, cancellationToken);
                break;
            case "Update":
                await UpdateAsync(actor, activity, cancellationToken);
                break;
            case "Delete":
                await DeleteAsync(actor, activity, cancellationToken);
                break;
        }
    }

    /// <summary>
    /// Once no local user has an accepted follow of an actor: removes their boosts, then their posts and the posts
    /// they boosted, unless something else still keeps them (see <see cref="DropUnkeptAsync"/>).
    /// </summary>
    // What a relay brings is only a pointer: the post's own server says what it is, whether it changed and whether
    // it's gone.
    private async Task HandleRelayedAsync(string? type, string? actor, string? objectId, CancellationToken cancellationToken)
    {
        if (objectId is null)
        {
            return;
        }

        switch (type)
        {
            case "Create" or "Announce":
                await StoreRelayedAsync(objectId, cancellationToken);
                break;
            case "Update":
                await RefreshFromOriginAsync(objectId, cancellationToken);
                break;
            case "Delete" when objectId == actor:
                if (await db.RemoteActors.AnyAsync(x => x.Uri == actor, cancellationToken) && await remoteActors.IsGoneAsync(actor, cancellationToken))
                {
                    await DeleteAccountAsync(actor, cancellationToken);
                }

                break;
            case "Delete":
                var post = await db.RemotePosts.Include(x => x.Media).FirstOrDefaultAsync(x => x.Uri == objectId, cancellationToken);
                if (post is not null && await remoteActors.IsGoneAsync(objectId, cancellationToken))
                {
                    db.RemotePosts.Remove(post);
                    await db.SaveChangesAsync(cancellationToken);
                }

                break;
        }
    }

    // A public photo post a relay brought, fetched from its own server and kept for the federated timeline.
    private async Task StoreRelayedAsync(string objectId, CancellationToken cancellationToken)
    {
        if (await db.RemotePosts.FirstOrDefaultAsync(x => x.Uri == objectId, cancellationToken) is { } stored)
        {
            if (stored.RelayedUtc is null && stored.Visibility == RemotePostVisibility.Public)
            {
                stored.RelayedUtc = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
            }

            return;
        }

        var (post, _) = await FromOriginAsync(objectId, cancellationToken);
        // The federated timeline is public posts only, as on Mastodon.
        if (post is null || post.Visibility != RemotePostVisibility.Public)
        {
            return;
        }

        post.RelayedUtc = DateTimeOffset.UtcNow;
        await SaveNewAsync(post, cancellationToken);
    }

    // False if it's stored already, having arrived another way at the same moment, or can't be stored as it is. Any other
    // failure is thrown, so whoever sent it tries again. The author can also have been given a new id just then, their old
    // row being gone: it's stored under the new one.
    private async Task<bool> SaveNewAsync(RemotePost post, CancellationToken cancellationToken)
    {
        if (await TakeNewIdAsync(post, cancellationToken))
        {
            return false;
        }

        var authorUri = db.RemoteActors.Local.FirstOrDefault(x => x.Id == post.RemoteActorId)?.Uri;
        for (var again = false; ; again = true)
        {
            db.RemotePosts.Add(post);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                break;
            }
            catch (DbUpdateException ex)
            {
                db.ChangeTracker.Clear();
                if (ex.IsUnstorable())
                {
                    logger.LogWarning(ex, "Couldn't store {Post}", post.Uri);
                    return false;
                }

                if (ex.IsDuplicate())
                {
                    return false;
                }

                if (again || authorUri is null || await db.RemoteActors.AnyAsync(x => x.Id == post.RemoteActorId, cancellationToken)
                    || await remoteActors.GetAsync(authorUri, refresh: true, cancellationToken) is not { } author)
                {
                    throw;
                }

                if (await db.RemotePosts.AnyAsync(x => x.Uri == post.Uri, cancellationToken))
                {
                    return false;
                }

                post.RemoteActor = null;
                post.RemoteActorId = author.Id;
                // Only now is it known that the author has a new id, and so that the post can be one that's stored.
                if (await TakeNewIdAsync(post, cancellationToken))
                {
                    return false;
                }
            }
        }

        await KeepEmojisAsync(post.Uri, post, cancellationToken);
        return true;
    }

    // A server that gave the author a new id can have given their posts new ones, so a post that looks new can be one that's
    // stored from before. It is if it was published at the same moment, and its old address leads to the new id, or has no post
    // while the two have an image or their text in common: an author can post several at once, and not all may be stored.
    // The stored one takes the new id and what's changed, and keeps its likes, comments and boosts. True if so. Throws while
    // the old address can't be asked, so it isn't stored twice.
    private async Task<bool> TakeNewIdAsync(RemotePost post, CancellationToken cancellationToken)
    {
        var author = await db.RemoteActors.FirstOrDefaultAsync(x => x.Id == post.RemoteActorId, cancellationToken);
        if (author?.IdChangedUtc is not { } changed)
        {
            return false;
        }

        // Some servers send the first or last time there is for one they don't have, which says nothing.
        if (post.PublishedUtc.Year is 1 or 9999)
        {
            return false;
        }

        // One of them may leave out the fraction of a second.
        var (from, to) = (post.PublishedUtc.AddSeconds(-1), post.PublishedUtc.AddSeconds(1));
        var same = await db.RemotePosts.Include(x => x.Media)
            .Where(x => x.RemoteActorId == author.Id && x.ReceivedUtc < changed && x.PublishedUtc > from && x.PublishedUtc < to && x.Uri != post.Uri)
            .OrderBy(x => x.Id)
            .Take(5)
            .ToListAsync(cancellationToken);
        RemotePost? stored = null, unasked = null;
        var alike = new List<RemotePost>();
        foreach (var old in same)
        {
            var (leads, empty) = await AskAsync(old);
            if (leads)
            {
                stored = old;
                break;
            }

            if (empty is null)
            {
                unasked = old;
            }
            else if (empty == true && IsLike(old))
            {
                alike.Add(old);
            }
        }

        if (stored is null && unasked is not null && DateTimeOffset.UtcNow - changed < UndecidedFor)
        {
            throw new UndecidedPostException($"{post.Uri} may be {unasked.Uri}, whose address doesn't answer now");
        }

        stored ??= alike.Count == 1 ? alike[0] : null;
        if (stored is null)
        {
            return false;
        }

        logger.LogInformation("{Old} is now {Post}: its server gave it a new id", stored.Uri, post.Uri);
        stored.Uri = post.Uri;
        stored.RelayedUtc ??= post.RelayedUtc;
        try
        {
            if (post.OriginUpdatedUtc < stored.OriginUpdatedUtc)
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                await SaveEditAsync(stored, post, post.OriginUpdatedUtc ?? stored.UpdatedUtc, cancellationToken);
            }
        }
        catch (DbUpdateException ex) when (ex.IsDuplicate())
        {
            // It arrived another way at the same moment.
            db.ChangeTracker.Clear();
        }
        catch (DbUpdateException ex) when (ex.IsUnstorable())
        {
            // As in SaveNewAsync: sending it again wouldn't help.
            db.ChangeTracker.Clear();
            logger.LogWarning(ex, "Couldn't store {Post}", post.Uri);
        }

        return true;

        bool IsLike(RemotePost old)
            => old.Media.Any(x => post.Media.Any(m => m.Url == x.Url)) || (!string.IsNullOrWhiteSpace(old.Content) && old.Content == post.Content);

        // Whether the old address leads to the new id, and if not whether there's no post there: null if it couldn't be
        // asked. Different software may well answer an address it doesn't know with a page.
        async Task<(bool Leads, bool? Empty)> AskAsync(RemotePost old)
        {
            if (RemoteActors.AddressOf(old.Uri, AllowHttp) is not { } address)
            {
                return (false, false);
            }

            using var now = await remoteActors.FetchObjectAsync(address, cancellationToken);
            if (now is null)
            {
                var answered = await remoteActors.WhetherGoneAsync(address, cancellationToken) is not null;
                // A followers-only post can be there all the same: see RefreshAsync.
                return (false, answered ? old.Visibility != RemotePostVisibility.FollowersOnly : null);
            }

            return (Text(now.RootElement, "id") == post.Uri && IdOf(now.RootElement, "attributedTo") == author.Uri, false);
        }
    }

    // Whether a post is one that's stored already can't be told now. Its server sends it again, or, for one from the
    // author's outbox, the copy that's stored stays as it is.
    private sealed class UndecidedPostException(string message) : Exception(message);

    // An edit a relay passed on: the stored copy is replaced by what the post's own server now says.
    private async Task RefreshFromOriginAsync(string objectId, CancellationToken cancellationToken)
    {
        var stored = await db.RemotePosts.Include(x => x.RemoteActor).Include(x => x.Media).FirstOrDefaultAsync(x => x.Uri == objectId, cancellationToken);
        if (stored is null)
        {
            return;
        }

        if (await remoteActors.IsGoneAsync(objectId, cancellationToken))
        {
            db.RemotePosts.Remove(stored);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        using var fetched = await remoteActors.FetchObjectAsync(objectId, cancellationToken);
        if (fetched is null)
        {
            return;
        }

        var obj = fetched.RootElement;
        if (Text(obj, "id") != objectId || IdOf(obj, "attributedTo") != stored.RemoteActor!.Uri)
        {
            return;
        }

        await ApplyEditAsync(stored, obj, null, DateTimeOffset.UtcNow, cancellationToken);
    }

    public async Task<int> PruneRelayedAsync(int retentionDays, CancellationToken cancellationToken = default)
    {
        if (retentionDays <= 0)
        {
            return 0;
        }

        var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays);
        var removed = 0;
        while (true)
        {
            var expired = await db.RemotePosts
                .Where(x => x.RelayedUtc != null && x.RelayedUtc < cutoff)
                .OrderBy(x => x.RelayedUtc)
                .Take(500)
                .ToListAsync(cancellationToken);
            if (expired.Count == 0)
            {
                return removed;
            }

            // Past retention a relayed post is kept only for the reasons any other remote post is.
            foreach (var post in expired)
            {
                post.RelayedUtc = null;
            }

            await db.SaveChangesAsync(cancellationToken);
            removed += await DropUnkeptAsync(db, [.. expired.Select(x => x.Id)], cancellationToken);
        }
    }

    public static async Task PruneUnfollowedAsync(AppDbContext db, Guid remoteActorId, CancellationToken cancellationToken = default)
    {
        if (await db.RemoteFollows.AnyAsync(x => x.RemoteActorId == remoteActorId && x.State == RemoteFollowState.Accepted, cancellationToken))
        {
            return;
        }

        var boosts = await db.RemoteBoosts.Where(x => x.BoosterId == remoteActorId).ToListAsync(cancellationToken);
        db.RemoteBoosts.RemoveRange(boosts);
        // Read again if someone follows them later.
        if (await db.RemoteActors.FirstOrDefaultAsync(x => x.Id == remoteActorId, cancellationToken) is { } actor)
        {
            actor.OutboxFetchedUtc = null;
        }

        await db.SaveChangesAsync(cancellationToken);

        var candidates = await db.RemotePosts.Where(x => x.RemoteActorId == remoteActorId).Select(x => x.Id).ToListAsync(cancellationToken);
        await DropUnkeptAsync(db, [.. candidates, .. boosts.Select(x => x.RemotePostId)], cancellationToken);
    }

    /// <summary>
    /// Removes those of <paramref name="postIds"/> nothing keeps any more: a post is kept while someone here follows
    /// its author or it has a boost (a remote account's boosts only last while their booster is followed; boosts by
    /// people here last until they're undone).
    /// </summary>
    public static async Task<int> DropUnkeptAsync(AppDbContext db, IReadOnlyCollection<Guid> postIds, CancellationToken cancellationToken = default)
    {
        if (postIds.Count == 0)
        {
            return 0;
        }

        if (db.Database.IsNpgsql())
        {
            // Held first, in one order, so of two transactions that each take away one of the last reasons to keep a
            // post, the second sees what the first did.
            var ids = postIds.Distinct().ToArray();
            await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "RemotePosts" WHERE "Id" = ANY({ids}) ORDER BY "Id" FOR UPDATE""", cancellationToken);
        }

        var unkept = await db.RemotePosts
            .Include(x => x.Media)
            .Where(x => postIds.Contains(x.Id))
            .Where(x => !db.RemoteFollows.Any(f => f.RemoteActorId == x.RemoteActorId && f.State == RemoteFollowState.Accepted))
            .Where(x => !db.RemoteBoosts.Any(b => b.RemotePostId == x.Id))
            .Where(x => !db.RemotePostBoosts.Any(b => b.RemotePostId == x.Id))
            .Where(x => x.RelayedUtc == null)
            .ToListAsync(cancellationToken);
        if (unkept.Count > 0)
        {
            db.RemotePosts.RemoveRange(unkept);
            await db.SaveChangesAsync(cancellationToken);
        }

        return unkept.Count;
    }

    public async Task<RemotePost?> KeepBoostedAsync(string objectId, CancellationToken cancellationToken = default)
    {
        var stored = await db.RemotePosts.FirstOrDefaultAsync(x => x.Uri == objectId, cancellationToken);
        if (stored is not null)
        {
            return stored;
        }

        // The booster isn't the author, so only what the author's server says counts.
        var (post, _) = await FromOriginAsync(objectId, cancellationToken);
        if (post is null || post.Visibility == RemotePostVisibility.FollowersOnly)
        {
            return null;
        }

        return await SaveNewAsync(post, cancellationToken)
            ? post
            : await db.RemotePosts.FirstOrDefaultAsync(x => x.Uri == objectId, cancellationToken);
    }

    public async Task<FetchPostResult> FetchAsync(string objectId, bool dryRun, CancellationToken cancellationToken = default)
    {
        if (await db.RemotePosts.AsNoTracking().Include(x => x.Media).FirstOrDefaultAsync(x => x.Uri == objectId, cancellationToken) is { } stored)
        {
            return new FetchPostResult(FetchPostOutcome.AlreadyStored, null, stored);
        }

        var (post, rejected) = await FromOriginAsync(objectId, cancellationToken);
        if (post is null)
        {
            return new FetchPostResult(FetchPostOutcome.Rejected, rejected, null);
        }

        // Public posts are kept as the relay would keep them; anything narrower only for an author someone here follows.
        if (post.Visibility == RemotePostVisibility.Public)
        {
            post.RelayedUtc = DateTimeOffset.UtcNow;
        }
        else if (post.Visibility == RemotePostVisibility.FollowersOnly || !await db.RemoteFollows.AnyAsync(x => x.RemoteActorId == post.RemoteActorId && x.State == RemoteFollowState.Accepted, cancellationToken))
        {
            return new FetchPostResult(FetchPostOutcome.Rejected, $"{post.Visibility.ToString().ToLowerInvariant()} post by an account nobody here follows", post);
        }

        if (dryRun)
        {
            return new FetchPostResult(FetchPostOutcome.WouldStore, null, post);
        }

        try
        {
            if (await SaveNewAsync(post, cancellationToken))
            {
                return new FetchPostResult(FetchPostOutcome.Stored, null, post);
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or UndecidedPostException)
        {
            return new FetchPostResult(FetchPostOutcome.Failed, ex.GetBaseException().Message, post);
        }

        return await db.RemotePosts.AsNoTracking().Include(x => x.Media).FirstOrDefaultAsync(x => x.Uri == objectId, cancellationToken) is { } other
            ? new FetchPostResult(FetchPostOutcome.AlreadyStored, null, other)
            : new FetchPostResult(FetchPostOutcome.Failed, "the post can't be stored", post);
    }

    public async Task<RefreshPostResult> RefreshAsync(string objectId, CancellationToken cancellationToken = default)
    {
        var stored = await db.RemotePosts.Include(x => x.RemoteActor).Include(x => x.Media).FirstOrDefaultAsync(x => x.Uri == objectId, cancellationToken);
        if (stored is null)
        {
            return new RefreshPostResult(RefreshPostOutcome.NotStored, null);
        }

        using var fetched = await remoteActors.FetchObjectAsync(objectId, cancellationToken);
        if (fetched is null)
        {
            // Mastodon answers 404 for a followers-only post to anyone not following, as this server's own actor isn't,
            // so for those not being able to fetch it says nothing about whether it's gone.
            if (stored.Visibility == RemotePostVisibility.FollowersOnly)
            {
                return new RefreshPostResult(RefreshPostOutcome.Failed, "couldn't be fetched; followers-only posts can't be checked");
            }

            if (!await remoteActors.IsGoneAsync(objectId, cancellationToken))
            {
                return new RefreshPostResult(RefreshPostOutcome.Failed, "couldn't be fetched from its server");
            }

            db.RemotePosts.Remove(stored);
            await db.SaveChangesAsync(cancellationToken);
            return new RefreshPostResult(RefreshPostOutcome.Removed, "gone from its server");
        }

        var obj = fetched.RootElement;
        if (Text(obj, "type") == "Tombstone")
        {
            db.RemotePosts.Remove(stored);
            await db.SaveChangesAsync(cancellationToken);
            return new RefreshPostResult(RefreshPostOutcome.Removed, "deleted on its server");
        }

        var problem = Text(obj, "id") != objectId ? $"its server gives a different id ({Text(obj, "id")})"
            : IdOf(obj, "attributedTo") != stored.RemoteActor!.Uri ? "its server gives another author"
            : null;
        if (problem is not null)
        {
            return new RefreshPostResult(RefreshPostOutcome.Failed, problem);
        }

        // Not an edit: it keeps the time it was last edited on its server, so refreshing doesn't mark it edited now.
        var updated = Text(obj, "updated") is null ? stored.UpdatedUtc : InboundChecks.TimeOr(obj, "updated", DateTimeOffset.UtcNow);
        return await ApplyEditAsync(stored, obj, null, updated, cancellationToken);
    }

    // Why a post that no longer parses is clearly not one to keep: addressed to no audience it can be shown to, or with
    // nothing left that's shown. Null when nothing says who it's for, as when that's only given on its Create, and it still
    // has something.
    private string? WhyNotShown(JsonElement obj, JsonElement? activity, RemoteActor author)
    {
        var addressed = IsAddressed(obj, activity);
        if (addressed && VisibilityOf(obj, activity, author) is null)
        {
            return "now a direct message";
        }

        return addressed || activity is not null || !Attachments(obj, AllowHttp).Any(x => x.Kind.IsShown() || x.Kind == RemoteMediaKind.Video) ? "no longer has photos" : null;
    }

    private static bool IsAddressed(JsonElement obj, JsonElement? activity)
        => new[] { obj, activity ?? obj }.Any(x => x.TryGetProperty("to", out _) || x.TryGetProperty("cc", out _));

    // A post fetched from its own server and parsed, unsaved, or why it can't be kept. What delivered the pointer
    // (a relay, a booster, an operator) isn't the author, so only what the author's server says counts.
    private async Task<(RemotePost? Post, string? Rejected)> FromOriginAsync(string objectId, CancellationToken cancellationToken)
    {
        using var fetched = await remoteActors.FetchObjectAsync(objectId, cancellationToken);
        if (fetched is null)
        {
            return (null, "couldn't be fetched from its server");
        }

        var obj = fetched.RootElement;
        var authorUri = IdOf(obj, "attributedTo");
        var rejected = authorUri is null ? "no attributedTo"
            : Text(obj, "id") != objectId ? $"its server gives a different id ({Text(obj, "id")})"
            : !SameOrigin(objectId, authorUri) ? $"author {authorUri} is on another server"
            : IsReply(obj) ? "a reply"
            : await InboundChecks.IsBlockedAsync(db, authorUri, cancellationToken) ? "author or server is blocked"
            : null;
        if (rejected is not null)
        {
            return (null, rejected);
        }

        var author = await StoredActorAsync(authorUri!, cancellationToken);
        if (author is null)
        {
            return (null, $"author {authorUri} couldn't be fetched");
        }

        var post = await ReadAsync(obj, null, author, null, cancellationToken);
        return post is null ? (null, "no photos or video, or a direct message") : (post, null);
    }

    public async Task<int> BackfillAsync(int maxActors = 5, CancellationToken cancellationToken = default)
    {
        var due = await db.RemoteActors
            .Where(a => a.OutboxFetchedUtc == null && db.RemoteFollows.Any(f => f.RemoteActorId == a.Id && f.State == RemoteFollowState.Accepted))
            .OrderBy(a => a.Id)
            .Take(Math.Max(1, maxActors))
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);

        foreach (var id in due)
        {
            // Read one at a time: a post that can't be stored makes the context forget what it holds.
            var actor = await db.RemoteActors.FirstOrDefaultAsync(a => a.Id == id && a.OutboxFetchedUtc == null, cancellationToken);
            if (actor is null)
            {
                continue;
            }

            // Marked first, so a server that's down or answers nonsense isn't asked again on every pass.
            actor.OutboxFetchedUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            try
            {
                await BackfillActorAsync(actor, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not read the outbox of {Actor}", actor.Uri);
            }
        }

        return due.Count;
    }

    // The actor's newest posts: from its outbox, newest first, reading up to BackfillPages pages until BackfillItems of
    // its own posts are found (an outbox of mostly boosts has few on its first page). Only pages on the actor's own
    // server are read, so what's embedded in them is as trustworthy as fetching each post. Pixelfed's outbox lists
    // no posts at all (just a count), and GoToSocial's lists none to non-followers; when the outbox gives nothing,
    // the actor's Atom feed (Pixelfed's /users/{name}.atom) is tried instead.
    private async Task BackfillActorAsync(RemoteActor actor, CancellationToken cancellationToken)
    {
        var found = await FromOutboxAsync();
        if (found == 0)
        {
            // No outbox is known, or it lists nothing by this id: the actor may have a new one, which its posts name.
            var (uri, outbox) = (actor.Uri, actor.OutboxUrl);
            actor = await remoteActors.GetAsync(uri, refresh: true, cancellationToken) ?? actor;
            found = actor.Uri != uri || actor.OutboxUrl != outbox ? await FromOutboxAsync() : 0;
        }

        async Task<int> FromOutboxAsync()
            => actor.OutboxUrl is { } url && SameOrigin(url, actor.Uri) ? await BackfillFromOutboxAsync(actor.Uri, url, cancellationToken) : 0;

        if (found == 0)
        {
            await BackfillFromFeedAsync(actor.Uri, cancellationToken);
        }
    }

    // How many of the actor's own posts (Creates) the outbox listed.
    private async Task<int> BackfillFromOutboxAsync(string actorUri, string outbox, CancellationToken cancellationToken)
    {
        using var collection = await remoteActors.FetchObjectAsync(outbox, cancellationToken);
        if (collection is null)
        {
            return 0;
        }

        var root = collection.RootElement;
        if (Items(root) is { Count: > 0 } inline)
        {
            return await StoreItemsAsync(actorUri, inline, BackfillItems, cancellationToken);
        }

        if (!root.TryGetProperty("first", out var first))
        {
            return 0;
        }

        var found = 0;
        JsonDocument? fetched = null;
        try
        {
            JsonElement? page = first.ValueKind == JsonValueKind.Object ? first : null;
            var next = first.ValueKind == JsonValueKind.String ? first.GetString() : null;
            for (var pages = 0; pages < BackfillPages && found < BackfillItems; pages++)
            {
                if (page is null)
                {
                    if (next is null || !SameOrigin(next, actorUri))
                    {
                        break;
                    }

                    fetched?.Dispose();
                    fetched = await remoteActors.FetchObjectAsync(next, cancellationToken);
                    if (fetched is null)
                    {
                        break;
                    }

                    page = fetched.RootElement;
                }

                var items = Items(page.Value);
                if (items.Count == 0)
                {
                    break;
                }

                found += await StoreItemsAsync(actorUri, items, BackfillItems - found, cancellationToken);
                next = IdOf(page.Value, "next");
                page = null;
            }
        }
        finally
        {
            fetched?.Dispose();
        }

        return found;
    }

    // The newest entries of the actor's Atom feed, where each entry's id is the post's ActivityPub id (as on Pixelfed).
    // Each is fetched from its own server, as a post id from anywhere else would be.
    private async Task BackfillFromFeedAsync(string actorUri, CancellationToken cancellationToken)
    {
        var feed = await remoteActors.FetchFeedAsync($"{actorUri}.atom", cancellationToken);
        if (feed is null)
        {
            return;
        }

        List<string> ids;
        try
        {
            using var reader = System.Xml.XmlReader.Create(new StringReader(feed), new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                XmlResolver = null
            });
            System.Xml.Linq.XNamespace atom = "http://www.w3.org/2005/Atom";
            ids = [.. System.Xml.Linq.XDocument.Load(reader).Descendants(atom + "entry")
                .Select(e => e.Element(atom + "id")?.Value.Trim())
                .OfType<string>()
                .Where(id => Uri.TryCreate(id, UriKind.Absolute, out _) && SameOrigin(id, actorUri))
                .Distinct()
                .Take(BackfillItems)];
        }
        catch (System.Xml.XmlException)
        {
            return;
        }

        foreach (var id in ids)
        {
            await TryStoreAsync(id, () => StoreFromOriginAsync(id, cancellationToken, expectedAuthor: actorUri));
        }
    }

    // The actor's own posts (Create) among a page's items, at most max of them; returns how many there were. Boosts
    // in the outbox aren't fetched.
    private async Task<int> StoreItemsAsync(string actorUri, List<JsonElement> items, int max, CancellationToken cancellationToken)
    {
        var creates = items
            .Where(x => x.ValueKind == JsonValueKind.Object && Text(x, "type") == "Create" && IdOf(x, "actor") == actorUri)
            .Take(Math.Max(0, max))
            .ToList();
        foreach (var create in creates)
        {
            if (!create.TryGetProperty("object", out var obj))
            {
                continue;
            }

            if (obj.ValueKind == JsonValueKind.Object)
            {
                await TryStoreAsync(Text(obj, "id"), () => StoreAsync(actorUri, obj, create, cancellationToken));
            }
            else if (obj.ValueKind == JsonValueKind.String)
            {
                await TryStoreAsync(obj.GetString(), () => StoreFromOriginAsync(obj.GetString()!, cancellationToken, expectedAuthor: actorUri));
            }
        }

        return creates.Count;
    }

    // Nobody sends these again, so one that can't be saved doesn't stop the rest.
    private async Task TryStoreAsync(string? postUri, Func<Task> store)
    {
        try
        {
            await store();
        }
        catch (Exception ex) when (ex is DbUpdateException or UndecidedPostException)
        {
            logger.LogWarning(ex, "Couldn't store {Post}", postUri);
            db.ChangeTracker.Clear();
        }
    }

    private static List<JsonElement> Items(JsonElement collection)
    {
        foreach (var name in new[] { "orderedItems", "items" })
        {
            if (collection.ValueKind == JsonValueKind.Object && collection.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array)
            {
                return [.. items.EnumerateArray()];
            }
        }

        return [];
    }

    // The author of a boosted post, stored so the post can name them.
    private async Task<RemoteActor?> StoredActorAsync(string actorUri, CancellationToken cancellationToken)
    {
        if (await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == actorUri, cancellationToken) is { } stored)
        {
            return stored;
        }

        var fetched = await remoteActors.GetAsync(actorUri, refresh: false, cancellationToken);
        if (fetched is null || fetched.Uri != actorUri)
        {
            return null;
        }

        if (db.Entry(fetched).State == EntityState.Detached)
        {
            db.RemoteActors.Add(fetched);
            await db.SaveChangesAsync(cancellationToken);
        }

        return fetched;
    }

    private async Task CreateAsync(string actorUri, JsonElement activity, CancellationToken cancellationToken)
    {
        if (!activity.TryGetProperty("object", out var obj))
        {
            return;
        }

        if (obj.ValueKind == JsonValueKind.String)
        {
            // Sent by reference: fetch it, from the server it names.
            await StoreFromOriginAsync(obj.GetString()!, cancellationToken, expectedAuthor: actorUri);
            return;
        }

        if (obj.ValueKind == JsonValueKind.Object)
        {
            await StoreAsync(actorUri, obj, activity, cancellationToken);
        }
    }

    private async Task StoreFromOriginAsync(string objectId, CancellationToken cancellationToken, string? expectedAuthor = null)
    {
        if (await db.RemotePosts.AnyAsync(x => x.Uri == objectId, cancellationToken))
        {
            return;
        }

        using var fetched = await remoteActors.FetchObjectAsync(objectId, cancellationToken);
        if (fetched is null)
        {
            return;
        }

        var obj = fetched.RootElement;
        var author = IdOf(obj, "attributedTo");
        // What came back must be the object asked for, from the server that hosts it.
        if (author is null || Text(obj, "id") != objectId || (expectedAuthor is not null && author != expectedAuthor))
        {
            return;
        }

        await StoreAsync(author, obj, null, cancellationToken);
    }

    private async Task StoreAsync(string actorUri, JsonElement obj, JsonElement? activity, CancellationToken cancellationToken)
    {
        var id = Text(obj, "id");
        if (id is null || IdOf(obj, "attributedTo") != actorUri || !SameOrigin(id, actorUri) || IsReply(obj))
        {
            return;
        }

        var author = await FollowedActorAsync(actorUri, cancellationToken);
        if (author is null || await db.RemotePosts.AnyAsync(x => x.Uri == id, cancellationToken))
        {
            return;
        }

        var post = await ReadAsync(obj, activity, author, null, cancellationToken);
        if (post is null)
        {
            return;
        }

        await SaveNewAsync(post, cancellationToken);
    }

    private async Task UpdateAsync(string actorUri, JsonElement activity, CancellationToken cancellationToken)
    {
        if (!activity.TryGetProperty("object", out var obj) || obj.ValueKind != JsonValueKind.Object || Text(obj, "id") is not { } id)
        {
            return;
        }

        var stored = await db.RemotePosts.Include(x => x.RemoteActor).Include(x => x.Media).FirstOrDefaultAsync(x => x.Uri == id, cancellationToken);
        if (stored is null)
        {
            // Never stored (from before the follow, or not a photo post until now): treat the edit as a new post.
            await StoreAsync(actorUri, obj, activity, cancellationToken);
            return;
        }

        if (stored.RemoteActor!.Uri != actorUri || IdOf(obj, "attributedTo") != actorUri || InboundChecks.IsOutdated(obj, stored.OriginUpdatedUtc))
        {
            return;
        }

        await ApplyEditAsync(stored, obj, activity, DateTimeOffset.UtcNow, cancellationToken);
    }

    // Makes the stored post what its server now says it is, or removes it if that's not one to keep. updatedUtc is when it
    // counts as edited: now for an Update, the Note's own time for a refresh.
    private async Task<RefreshPostResult> ApplyEditAsync(RemotePost stored, JsonElement obj, JsonElement? activity, DateTimeOffset? updatedUtc, CancellationToken cancellationToken)
    {
        var edited = await ReadAsync(obj, activity, stored.RemoteActor!, stored, cancellationToken);
        if (edited is not null)
        {
            await SaveEditAsync(stored, edited, updatedUtc, cancellationToken);
            return new RefreshPostResult(RefreshPostOutcome.Refreshed, null);
        }

        if (WhyNotShown(obj, activity, stored.RemoteActor!) is not { } reason)
        {
            return new RefreshPostResult(RefreshPostOutcome.Failed, "doesn't say who it's for; left as it is");
        }

        db.RemotePosts.Remove(stored);
        await db.SaveChangesAsync(cancellationToken);
        return new RefreshPostResult(RefreshPostOutcome.Removed, reason);
    }

    private async Task SaveEditAsync(RemotePost stored, RemotePost edited, DateTimeOffset? updatedUtc, CancellationToken cancellationToken)
    {
        stored.Url = edited.Url;
        stored.Content = edited.Content;
        stored.ContentWarning = edited.ContentWarning;
        stored.Sensitive = edited.Sensitive;
        stored.License = edited.License;
        stored.Tags = edited.Tags;
        stored.Mentions = edited.Mentions;
        stored.UpdatedUtc = updatedUtc;
        stored.OriginUpdatedUtc = edited.OriginUpdatedUtc ?? stored.OriginUpdatedUtc;
        // Mastodon never changes it. An author who narrows a post elsewhere means it, so that's followed; nothing
        // needs an edit to widen one.
        if (edited.Visibility > stored.Visibility)
        {
            stored.Visibility = edited.Visibility;
        }
        else if (edited.Visibility < stored.Visibility)
        {
            logger.LogDebug("An edit of {Uri} would make it {Edited}; it stays {Stored}", stored.Uri, edited.Visibility, stored.Visibility);
        }

        (stored.PendingMedia, stored.MediaCheckUtc, stored.MediaChecks) = (edited.PendingMedia, edited.MediaCheckUtc, 0);

        // What the author took out goes at once. If that leaves nothing that can be shown yet, the post isn't either: see
        // ApiRemotePostsController.VisibleTo.
        ReplaceMedia(stored, edited.Media);

        await db.SaveChangesAsync(cancellationToken);
        await KeepEmojisAsync(stored.Uri, edited, cancellationToken);
    }

    // An attachment that was there already stays the same one.
    private void ReplaceMedia(RemotePost stored, IReadOnlyList<RemotePostMedia> media)
    {
        var before = stored.Media.ToList();
        foreach (var item in media)
        {
            var same = before.FirstOrDefault(x => x.Url == item.Url);
            if (same is null)
            {
                item.RemotePostId = stored.Id;
                db.RemotePostMedia.Add(item);
                continue;
            }

            before.Remove(same);
            // Known to be a GIF, whatever this time's check could say.
            var kind = same.Kind == RemoteMediaKind.Gif && item.Kind == RemoteMediaKind.Video ? same.Kind : item.Kind;
            (same.Position, same.MediaType, same.Kind, same.Width, same.Height, same.BlurHash, same.AltText)
                = (item.Position, item.MediaType, kind, item.Width, item.Height, item.BlurHash, item.AltText);
        }

        db.RemotePostMedia.RemoveRange(before);
    }

    public async Task<int> CheckMediaAsync(int max = 10, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await db.RemotePosts.Where(x => x.MediaCheckUtc <= now).OrderBy(x => x.MediaCheckUtc).Select(x => x.Id).Take(max).ToListAsync(cancellationToken);
        foreach (var id in due)
        {
            try
            {
                await CheckMediaAsync(id, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // It's due again later, so it doesn't hold up the others.
                logger.LogWarning(ex, "Checking the media of post {PostId} failed", id);
                db.ChangeTracker.Clear();
            }
        }

        return due.Count;
    }

    private async Task CheckMediaAsync(Guid id, CancellationToken cancellationToken)
    {
        var post = await db.RemotePosts.Include(x => x.Media).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (post is null)
        {
            return;
        }

        if (post.PendingMedia is not { } pending)
        {
            await SaveUnlessEditedAsync(post.MediaCheckUtc, () => post.MediaCheckUtc = null);
            return;
        }

        // Counted first, so it is however this goes. In whole milliseconds, as the database doesn't keep every digit.
        var next = DateTimeOffset.FromUnixTimeMilliseconds((DateTimeOffset.UtcNow + (FirstMediaCheck * Math.Pow(2, post.MediaChecks + 1))).ToUnixTimeMilliseconds());
        if (!await SaveUnlessEditedAsync(post.MediaCheckUtc, () => (post.MediaChecks, post.MediaCheckUtc) = (post.MediaChecks + 1, next)))
        {
            return;
        }

        var media = pending.Select((x, i) => new RemotePostMedia
        {
            Position = i,
            Url = x.Url,
            MediaType = x.MediaType,
            Kind = x.Kind,
            Width = x.Width,
            Height = x.Height,
            BlurHash = x.BlurHash,
            AltText = x.AltText
        }).ToList();

        // Each time starts further on, so a few that never answer don't keep the rest from their turn.
        var open = media.Where((_, i) => !pending[i].Checked).ToList();
        var start = open.Count == 0 ? 0 : post.MediaChecks * MaxGifChecks % open.Count;
        var (gifs, uncheckedUrls) = await GifsAmongAsync([.. open[start..], .. open[..start]], post, cancellationToken);
        MarkGifs(media, gifs);
        await SaveUnlessEditedAsync(next, () => Settle(post, media, uncheckedUrls));

        // Each edit sets the time of the next check, or that there's none. What it says is newer than what was read here.
        // The row is locked, so an edit that comes just now waits.
        async Task<bool> SaveUnlessEditedAsync(DateTimeOffset? seen, Action change)
        {
            await using var transaction = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
            var due = transaction is null
                ? await db.RemotePosts.AsNoTracking().Where(x => x.Id == id).Select(x => x.MediaCheckUtc).FirstOrDefaultAsync(cancellationToken)
                : (await db.Database.SqlQuery<DateTimeOffset?>($"""SELECT "MediaCheckUtc" AS "Value" FROM "RemotePosts" WHERE "Id" = {id} FOR UPDATE""").ToListAsync(cancellationToken)).FirstOrDefault();
            if (due != seen)
            {
                return false;
            }

            change();
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return true;
        }
    }

    private void Settle(RemotePost post, List<RemotePostMedia> media, IReadOnlySet<string> uncheckedUrls)
    {
        // What still can't be checked by the last time counts as a video, as it does for a file that can't be read.
        var settled = uncheckedUrls.Count == 0 || post.MediaChecks >= MaxMediaChecks;
        if (settled)
        {
            (post.PendingMedia, post.MediaCheckUtc, post.MediaChecks) = (null, null, 0);
        }
        else
        {
            post.PendingMedia = Pending(media, uncheckedUrls);
        }

        if (media.Any(x => x.Kind.IsShown()))
        {
            ReplaceMedia(post, media);
        }
        else if (settled)
        {
            // It was edited down to no images.
            db.RemotePosts.Remove(post);
        }
    }

    // An emoji belongs to the author's server, which the post's id is on too.
    private Task KeepEmojisAsync(string postUri, RemotePost parsed, CancellationToken cancellationToken)
        => CustomEmojis.KeepAsync(db, CustomEmojis.DomainOf(postUri), parsed.EmojiTags, cancellationToken);

    private async Task DeleteAsync(string actorUri, JsonElement activity, CancellationToken cancellationToken)
    {
        var target = IdOf(activity, "object");
        if (target is null)
        {
            return;
        }

        if (target == actorUri)
        {
            await DeleteAccountAsync(actorUri, cancellationToken);
            return;
        }

        var post = await db.RemotePosts.Include(x => x.Media).FirstOrDefaultAsync(x => x.Uri == target && x.RemoteActor!.Uri == actorUri, cancellationToken);
        if (post is not null)
        {
            db.RemotePosts.Remove(post);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task DeleteAccountAsync(string actorUri, CancellationToken cancellationToken)
    {
        await ForgetAccountAsync(db, actorUri, cancellationToken);
        logger.LogInformation("Removed posts and follows for deleted account {Actor}", actorUri);
    }

    /// <summary>The account itself was deleted: forgets its posts, its boosts and every follow in either direction.</summary>
    public static async Task ForgetAccountAsync(AppDbContext db, string actorUri, CancellationToken cancellationToken = default)
    {
        var actor = await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == actorUri, cancellationToken);
        var boosted = new List<Guid>();
        if (actor is not null)
        {
            db.RemotePosts.RemoveRange(await db.RemotePosts.Include(x => x.Media).Where(x => x.RemoteActorId == actor.Id).ToListAsync(cancellationToken));
            db.RemoteFollows.RemoveRange(db.RemoteFollows.Where(x => x.RemoteActorId == actor.Id));
            var boosts = await db.RemoteBoosts.Where(x => x.BoosterId == actor.Id).ToListAsync(cancellationToken);
            boosted.AddRange(boosts.Select(x => x.RemotePostId));
            db.RemoteBoosts.RemoveRange(boosts);
        }

        db.FollowRequests.RemoveRange(db.FollowRequests.Where(x => x.RemoteActorId == actorUri));
        await db.SaveChangesAsync(cancellationToken);
        await DropUnkeptAsync(db, boosted, cancellationToken);
    }

    // The author, if someone here follows them, and neither they nor their server is blocked.
    private async Task<RemoteActor?> FollowedActorAsync(string actorUri, CancellationToken cancellationToken)
    {
        var actor = await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == actorUri, cancellationToken);
        if (actor is null
            || !await db.RemoteFollows.AnyAsync(x => x.RemoteActorId == actor.Id && x.State == RemoteFollowState.Accepted, cancellationToken)
            || await db.BlockedUsers.AnyAsync(x => x.RemoteActorId == actorUri && !x.ShadowSilence, cancellationToken))
        {
            return null;
        }

        return await DomainBlocks.IsSuspendedAsync(db, actor.Domain, cancellationToken) ? null : actor;
    }

    private bool AllowHttp => options.Value.AllowLocalNetwork;

    // Reads a remote object into an unsaved post, as Parse does, once its MP4s are checked for being GIFs. If some couldn't
    // be, it's to be done again later. An edit of what's stored is read even if that leaves nothing to show for now.
    private async Task<RemotePost?> ReadAsync(JsonElement obj, JsonElement? activity, RemoteActor author, RemotePost? stored, CancellationToken cancellationToken)
    {
        var (gifs, uncheckedUrls) = await GifsAmongAsync(Attachments(obj, AllowHttp).Take(MaxMedia), stored, cancellationToken);
        // An edit that doesn't say who it's for is for the same people.
        var audience = activity is null || IsAddressed(obj, activity) ? null : stored?.Visibility;
        var post = Parse(obj, activity, author, AllowHttp, gifs, stored is null ? null : uncheckedUrls, audience);
        if (post is not null && uncheckedUrls.Count > 0)
        {
            post.PendingMedia = Pending(post.Media, uncheckedUrls);
            post.MediaCheckUtc = DateTimeOffset.UtcNow + FirstMediaCheck;
        }

        return post;
    }

    private static List<PendingAttachment> Pending(IEnumerable<RemotePostMedia> media, IReadOnlySet<string> uncheckedUrls)
        => [.. media.Select(x => new PendingAttachment(x.Url, x.MediaType, x.Kind, x.Width, x.Height, x.BlurHash, x.AltText, !uncheckedUrls.Contains(x.Url)))];

    // Which MP4s among the attachments turn out to be GIFs (see IRemoteGifs), and which couldn't be checked. One stored as a
    // GIF is known to be. One stored as a video may only be that because it couldn't be checked.
    private async Task<(IReadOnlySet<string> Gifs, IReadOnlySet<string> Unchecked)> GifsAmongAsync(IEnumerable<RemotePostMedia> media, RemotePost? stored, CancellationToken cancellationToken)
    {
        var (gifs, uncheckedUrls) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        var known = (stored?.Media ?? []).Where(x => x.Kind == RemoteMediaKind.Gif).Select(x => x.Url).ToHashSet(StringComparer.Ordinal);
        var checks = 0;
        foreach (var url in media.Where(x => x.Kind == RemoteMediaKind.Video && x.MediaType is null or "video/mp4").Select(x => x.Url).Distinct(StringComparer.Ordinal))
        {
            if (known.Contains(url))
            {
                gifs.Add(url);
                continue;
            }

            // The rest are for later, but one that's known already can still follow.
            if (checks++ >= MaxGifChecks)
            {
                uncheckedUrls.Add(url);
                continue;
            }

            switch (remoteGifs is null ? null : await remoteGifs.IsGifAsync(url, cancellationToken))
            {
                case true:
                    gifs.Add(url);
                    break;
                case null:
                    uncheckedUrls.Add(url);
                    break;
            }
        }

        return (gifs, uncheckedUrls);
    }

    private static void MarkGifs(IEnumerable<RemotePostMedia> media, IReadOnlySet<string>? gifs)
    {
        foreach (var video in media.Where(x => x.Kind == RemoteMediaKind.Video && gifs?.Contains(x.Url) == true))
        {
            video.Kind = RemoteMediaKind.Gif;
        }
    }

    /// <summary>
    /// Reads a remote object into a post, or null when it isn't one to keep: a direct message, or nothing to show
    /// as a photo post (no image attachment, and no video among <paramref name="gifs"/>, the MP4s found to be GIFs). With
    /// <paramref name="uncheckedUrls"/>, one that may turn out to have something to show is read too.
    /// </summary>
    public static RemotePost? Parse(JsonElement obj, JsonElement? activity, RemoteActor author, bool allowHttp = false, IReadOnlySet<string>? gifs = null, IReadOnlySet<string>? uncheckedUrls = null, RemotePostVisibility? audience = null)
    {
        var visibility = VisibilityOf(obj, activity, author) ?? audience;
        if (visibility is null)
        {
            return null;
        }

        var media = Attachments(obj, allowHttp).Take(MaxMedia).Select((m, i) => { m.Position = i; return m; }).ToList();
        MarkGifs(media, gifs);
        if (!media.Any(x => x.Kind.IsShown() || uncheckedUrls?.Contains(x.Url) == true))
        {
            return null;
        }

        var content = Text(obj, "content") ?? FirstMapValue(obj, "contentMap") ?? Text(obj, "name") ?? string.Empty;
        var now = DateTimeOffset.UtcNow;
        var published = InboundChecks.TimeOr(obj, "published", now);
        var warning = Text(obj, "summary") is { } summary ? ActivityPubText.FromHtml(summary) : null;
        var text = Truncate(ActivityPubText.FromHtml(content), MaxContentLength);

        return new RemotePost
        {
            Uri = Text(obj, "id")!,
            RemoteActorId = author.Id,
            Url = UrlOf(obj, allowHttp),
            Content = text,
            ContentWarning = string.IsNullOrWhiteSpace(warning) ? null : Truncate(warning.Trim(), PostLimits.MaxContentWarningLength),
            Sensitive = obj.TryGetProperty("sensitive", out var s) && s.ValueKind == JsonValueKind.True,
            License = PhotoLicenses.FromActivityPub(obj),
            Tags = HashtagsOf(obj),
            Mentions = RemoteMentions.Of(obj, author.Uri, author.Domain, content, text),
            Visibility = visibility.Value,
            PublishedUtc = published,
            OriginUpdatedUtc = InboundChecks.EditTimeOf(obj),
            Media = media,
            EmojiTags = CustomEmojis.TagsOf(obj)
        };
    }

    // Public in "to" is public; in "cc" only, unlisted; addressed to the author's followers, followers-only.
    // Anything else is a direct message.
    private static RemotePostVisibility? VisibilityOf(JsonElement obj, JsonElement? activity, RemoteActor author)
    {
        var source = obj.TryGetProperty("to", out _) || obj.TryGetProperty("cc", out _) ? obj : activity ?? obj;
        var to = Strings(source, "to");
        var cc = Strings(source, "cc");
        if (to.Any(PublicAddresses.Contains))
        {
            return RemotePostVisibility.Public;
        }

        if (cc.Any(PublicAddresses.Contains))
        {
            return RemotePostVisibility.Unlisted;
        }

        return author.FollowersUrl is { } followers && to.Concat(cc).Contains(followers)
            ? RemotePostVisibility.FollowersOnly
            : null;
    }

    private static IEnumerable<RemotePostMedia> Attachments(JsonElement obj, bool allowHttp)
    {
        if (!obj.TryGetProperty("attachment", out var attachment))
        {
            yield break;
        }

        var items = attachment.ValueKind switch
        {
            JsonValueKind.Array => attachment.EnumerateArray().ToList(),
            JsonValueKind.Object => [attachment],
            _ => []
        };

        foreach (var item in items.Where(x => x.ValueKind == JsonValueKind.Object))
        {
            var (url, linkType) = LinkOf(item, allowHttp);
            if (url is null)
            {
                continue;
            }

            var mediaType = Text(item, "mediaType") ?? linkType;
            var name = Text(item, "name");
            yield return new RemotePostMedia
            {
                Url = url,
                MediaType = mediaType is { Length: <= 100 } ? mediaType : null,
                Kind = KindOf(Text(item, "type"), mediaType),
                Width = PositiveInt(item, "width"),
                Height = PositiveInt(item, "height"),
                BlurHash = Text(item, "blurhash") is { Length: <= 100 } hash ? hash : null,
                AltText = string.IsNullOrWhiteSpace(name) ? null : Truncate(name.Trim(), PostLimits.MaxAltTextLength)
            };
        }
    }

    private static RemoteMediaKind KindOf(string? type, string? mediaType)
    {
        if (mediaType is not null)
        {
            return mediaType.Split('/')[0].ToLowerInvariant() switch
            {
                "image" => RemoteMediaKind.Image,
                "video" => RemoteMediaKind.Video,
                "audio" => RemoteMediaKind.Audio,
                _ => RemoteMediaKind.Other
            };
        }

        return type switch
        {
            "Image" => RemoteMediaKind.Image,
            "Video" => RemoteMediaKind.Video,
            "Audio" => RemoteMediaKind.Audio,
            _ => RemoteMediaKind.Other
        };
    }

    // An attachment's url: a string, a Link object, or a list of Links (the first with a usable href wins).
    private static (string? Url, string? MediaType) LinkOf(JsonElement item, bool allowHttp)
    {
        if (!item.TryGetProperty("url", out var url))
        {
            return (null, null);
        }

        var candidates = url.ValueKind switch
        {
            JsonValueKind.Array => url.EnumerateArray().ToList(),
            _ => [url]
        };

        foreach (var candidate in candidates)
        {
            var href = candidate.ValueKind == JsonValueKind.String ? candidate.GetString() : Text(candidate, "href");
            if (WebUrl(href, allowHttp) is { } safe)
            {
                return (safe, candidate.ValueKind == JsonValueKind.Object ? Text(candidate, "mediaType") : null);
            }
        }

        return (null, null);
    }

    // The post's own page: url as a string, or the text/html Link among several.
    private static string? UrlOf(JsonElement obj, bool allowHttp)
    {
        if (!obj.TryGetProperty("url", out var url))
        {
            return null;
        }

        if (url.ValueKind == JsonValueKind.String)
        {
            return WebUrl(url.GetString(), allowHttp);
        }

        var links = url.ValueKind == JsonValueKind.Array ? url.EnumerateArray().ToList() : [url];
        var html = links.FirstOrDefault(l => l.ValueKind == JsonValueKind.Object && Text(l, "mediaType") == "text/html");
        var chosen = html.ValueKind == JsonValueKind.Object ? html : links.FirstOrDefault();
        return WebUrl(chosen.ValueKind == JsonValueKind.String ? chosen.GetString() : chosen.ValueKind == JsonValueKind.Object ? Text(chosen, "href") : null, allowHttp);
    }

    private static List<string> HashtagsOf(JsonElement obj)
    {
        if (!obj.TryGetProperty("tag", out var tag))
        {
            return [];
        }

        var items = tag.ValueKind == JsonValueKind.Array ? tag.EnumerateArray().ToList() : [tag];
        return items
            .Where(x => x.ValueKind == JsonValueKind.Object && Text(x, "type") == "Hashtag")
            .Select(x => PostTags.Clean(Text(x, "name") ?? string.Empty))
            .Where(x => x.Length > 0)
            .Distinct()
            .Take(MaxTags)
            .ToList();
    }

    private static bool IsReply(JsonElement obj)
        => obj.TryGetProperty("inReplyTo", out var reply) && reply.ValueKind is JsonValueKind.String or JsonValueKind.Object;

    private static bool SameOrigin(string a, string b)
        => Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
           && string.Equals(x.Authority, y.Authority, StringComparison.OrdinalIgnoreCase);

    private static string? WebUrl(string? value, bool allowHttp)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttps || (allowHttp && uri.Scheme == Uri.UriSchemeHttp))
           && value!.Length <= 2048
            ? uri.ToString()
            : null;

    private static string? Text(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // A property holding an id: the string itself, or an object's "id" (the first, for a list).
    private static string? IdOf(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            value = value.EnumerateArray().FirstOrDefault();
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object => Text(value, "id"),
            _ => null
        };
    }

    private static string? FirstMapValue(JsonElement element, string property)
        => element.TryGetProperty(property, out var map) && map.ValueKind == JsonValueKind.Object
            ? map.EnumerateObject().Select(p => p.Value).FirstOrDefault(v => v.ValueKind == JsonValueKind.String).GetString()
            : null;

    private static List<string> Strings(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return [];
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array => [.. value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)],
            _ => []
        };
    }

    private static int? PositiveInt(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n > 0 ? n : null;

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

public enum FetchPostOutcome
{
    AlreadyStored,
    Stored,
    WouldStore,
    Rejected,
    Failed
}

/// <summary>What <see cref="IRemotePosts.FetchAsync"/> did: <c>Reason</c> says why for Rejected and Failed.</summary>
public sealed record FetchPostResult(FetchPostOutcome Outcome, string? Reason, RemotePost? Post);

public enum RefreshPostOutcome
{
    Refreshed,
    Removed,
    NotStored,
    Failed
}

/// <summary>What <see cref="IRemotePosts.RefreshAsync"/> did: <c>Reason</c> says why for Removed and Failed.</summary>
public sealed record RefreshPostResult(RefreshPostOutcome Outcome, string? Reason);
