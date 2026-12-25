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
            }
        }

        await KeepEmojisAsync(post.Uri, post, cancellationToken);
        return true;
    }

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

        await ApplyEditAsync(stored, obj, null, cancellationToken);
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
        catch (DbUpdateException ex)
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
        var parsed = Parse(obj, null, stored.RemoteActor!, AllowHttp, await GifsAsync(obj, cancellationToken));
        var reason = parsed is null ? WhyNotShown(obj, stored.RemoteActor!) : null;
        if (parsed is null && reason is null)
        {
            // Nothing says it changed: a GIF check that failed, or addressing given only on its Create.
            return new RefreshPostResult(RefreshPostOutcome.Failed, "couldn't be read as a photo post; left as it is");
        }

        await SaveEditAsync(stored, parsed, updated, cancellationToken);
        return parsed is null
            ? new RefreshPostResult(RefreshPostOutcome.Removed, reason)
            : new RefreshPostResult(RefreshPostOutcome.Refreshed, null);
    }

    // Why a post that no longer parses is clearly not one to keep: addressed to no audience it can be shown to, or with
    // no photo or video left (a video may be a GIF). Null when it isn't clear.
    private string? WhyNotShown(JsonElement obj, RemoteActor author)
    {
        var addressed = obj.TryGetProperty("to", out _) || obj.TryGetProperty("cc", out _);
        if (addressed && VisibilityOf(obj, null, author) is null)
        {
            return "now a direct message";
        }

        return Attachments(obj, AllowHttp).Any(x => x.Kind is RemoteMediaKind.Image or RemoteMediaKind.Gif or RemoteMediaKind.Video)
            ? null
            : "no longer has photos";
    }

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

        var post = Parse(obj, null, author, AllowHttp, await GifsAsync(obj, cancellationToken));
        return post is null ? (null, "no photos or video, or a direct message") : (post, null);
    }

    public async Task<int> BackfillAsync(int maxActors = 5, CancellationToken cancellationToken = default)
    {
        var due = await db.RemoteActors
            .Where(a => a.OutboxFetchedUtc == null && db.RemoteFollows.Any(f => f.RemoteActorId == a.Id && f.State == RemoteFollowState.Accepted))
            .OrderBy(a => a.Id)
            .Take(Math.Max(1, maxActors))
            .ToListAsync(cancellationToken);

        foreach (var actor in due)
        {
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
        catch (DbUpdateException ex)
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

        var post = Parse(obj, activity, author, AllowHttp, await GifsAsync(obj, cancellationToken));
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

        await ApplyEditAsync(stored, obj, activity, cancellationToken);
    }

    private async Task ApplyEditAsync(RemotePost stored, JsonElement obj, JsonElement? activity, CancellationToken cancellationToken)
        => await SaveEditAsync(stored, Parse(obj, activity, stored.RemoteActor!, AllowHttp, await GifsAsync(obj, cancellationToken)), DateTimeOffset.UtcNow, cancellationToken);

    // Null removes it. updatedUtc is when it counts as edited: now for an Update, the Note's own time for a refresh.
    private async Task SaveEditAsync(RemotePost stored, RemotePost? edited, DateTimeOffset? updatedUtc, CancellationToken cancellationToken)
    {
        if (edited is null)
        {
            // Edited down to no images, or into something we don't keep.
            db.RemotePosts.Remove(stored);
        }
        else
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

            db.RemotePostMedia.RemoveRange(stored.Media);
            foreach (var media in edited.Media)
            {
                media.RemotePostId = stored.Id;
                db.RemotePostMedia.Add(media);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        if (edited is not null)
        {
            await KeepEmojisAsync(stored.Uri, edited, cancellationToken);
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
            || await db.BlockedUsers.AnyAsync(x => x.RemoteActorId == actorUri, cancellationToken))
        {
            return null;
        }

        return await DomainBlocks.IsSuspendedAsync(db, actor.Domain, cancellationToken) ? null : actor;
    }

    private bool AllowHttp => options.Value.AllowLocalNetwork;

    /// <summary>The addresses of the post's MP4 attachments that turn out to be GIFs (see <see cref="IRemoteGifs"/>).</summary>
    private async Task<IReadOnlySet<string>> GifsAsync(JsonElement obj, CancellationToken cancellationToken)
    {
        var gifs = new HashSet<string>(StringComparer.Ordinal);
        if (remoteGifs is null)
        {
            return gifs;
        }

        var videos = Attachments(obj, AllowHttp)
            .Take(MaxMedia)
            .Where(x => x.Kind == RemoteMediaKind.Video && x.MediaType is null or "video/mp4")
            .Select(x => x.Url)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxGifChecks);
        foreach (var url in videos)
        {
            if (await remoteGifs.IsGifAsync(url, cancellationToken))
            {
                gifs.Add(url);
            }
        }

        return gifs;
    }

    /// <summary>
    /// Reads a remote object into a post, or null when it isn't one to keep: a direct message, or nothing to show
    /// as a photo post (no image attachment, and no video among <paramref name="gifs"/>, the MP4s found to be GIFs).
    /// </summary>
    public static RemotePost? Parse(JsonElement obj, JsonElement? activity, RemoteActor author, bool allowHttp = false, IReadOnlySet<string>? gifs = null)
    {
        var visibility = VisibilityOf(obj, activity, author);
        if (visibility is null)
        {
            return null;
        }

        var media = Attachments(obj, allowHttp).Take(MaxMedia).Select((m, i) => { m.Position = i; return m; }).ToList();
        foreach (var video in media.Where(x => x.Kind == RemoteMediaKind.Video && gifs?.Contains(x.Url) == true))
        {
            video.Kind = RemoteMediaKind.Gif;
        }

        if (!media.Any(x => x.Kind.IsShown()))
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
