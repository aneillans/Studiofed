using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public interface IRemoteActors
{
    /// <summary>Finds @user@server through WebFinger and fetches their actor. Null when it can't be found.</summary>
    Task<RemoteActor?> ResolveHandleAsync(string username, string domain, CancellationToken cancellationToken = default);

    /// <summary>
    /// The stored actor, refreshed from their server when older than a day or when <paramref name="refresh"/> is set.
    /// Unchanged when that fails, except that an actor whose server answers HTTP 410 is removed, with everything of
    /// theirs, and null comes back. An actor whose server gives it a new id comes back under that one, with everything
    /// kept about it moved there.
    /// </summary>
    Task<RemoteActor?> GetAsync(string actorUri, bool refresh = false, CancellationToken cancellationToken = default);

    /// <summary>The actor whose key <paramref name="keyId"/> names (its URL without the fragment), with its public key.</summary>
    Task<RemoteActor?> GetByKeyIdAsync(string keyId, bool refresh = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the actor is stored here: anything kept about a remote actor (posts, follows, likes, comments) came
    /// in under their verified signature, which stored them. The default (for test doubles) says yes.
    /// </summary>
    Task<bool> IsKnownAsync(string actorUri, CancellationToken cancellationToken = default) => Task.FromResult(true);

    /// <summary>
    /// Fetches an ActivityPub object by its id (signed when <c>Federation:SignedFetch</c> is on), or null if it
    /// can't be fetched. The caller decides whether to trust what comes back.
    /// </summary>
    Task<JsonDocument?> FetchObjectAsync(string uri, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the object's own server says it's gone: HTTP 404 or 410, or a Tombstone. False when it's still there
    /// or the server can't be reached, so a failed fetch never counts as a deletion.
    /// </summary>
    Task<bool> IsGoneAsync(string uri, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>As <see cref="IsGoneAsync"/>, but null when its server couldn't be asked: it can't be reached, or is busy or failing.</summary>
    async Task<bool?> WhetherGoneAsync(string uri, CancellationToken cancellationToken = default) => await IsGoneAsync(uri, cancellationToken);

    /// <summary>
    /// Fetches an Atom feed's text (unsigned, as a feed reader would), or null if there isn't one. Used when an
    /// account's outbox lists no posts, as Pixelfed's never does. The default (for test doubles) finds none.
    /// </summary>
    Task<string?> FetchFeedAsync(string url, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
}

/// <summary>
/// Fetches and stores remote actors. Fetches are signed with the instance admin's key, since servers in
/// Mastodon's secure mode refuse unsigned ones, and an actor is only accepted from its own id: a document found
/// anywhere else on its server only says where to look.
/// </summary>
public sealed partial class RemoteActors(
    AppDbContext db,
    IHttpClientFactory httpClientFactory,
    IInstanceActor instanceActor,
    IActivityPubSignatureService signatures,
    IHttpContextAccessor httpContextAccessor,
    PublicUrls urls,
    IOptions<FederationOptions> options,
    ILogger<RemoteActors> logger) : IRemoteActors
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);

    // Mention lookups have 10 seconds in all.
    private static readonly TimeSpan OldIdsBudget = TimeSpan.FromSeconds(5);

    // How much of that WebFinger can take, so there's some left for asking the old ids themselves.
    private static readonly TimeSpan WebFingerBudget = TimeSpan.FromSeconds(3);

    // How many rows with the same handle one look asks. More than a server should ever have left behind.
    private const int MaxOldIds = 20;

    // When a look for old ids that couldn't be finished is tried again.
    private static readonly TimeSpan OldIdsRetry = TimeSpan.FromMinutes(15);

    // For what follows a move that's been made, which doesn't end with the request that led to it.
    private static readonly TimeSpan AfterMoveBudget = TimeSpan.FromSeconds(10);
    private const string ActivityJson = "application/activity+json, application/ld+json; profile=\"https://www.w3.org/ns/activitystreams\"";

    public async Task<RemoteActor?> ResolveHandleAsync(string username, string domain, CancellationToken cancellationToken = default)
    {
        username = username.Trim().TrimStart('@');
        domain = domain.Trim().ToLowerInvariant();
        if (username.Length == 0 || !HostPattern().IsMatch(domain))
        {
            return null;
        }

        // An id the actor no longer has can still be stored: the one fetched last is the one in use.
        var known = await db.RemoteActors
            .Where(x => x.Username.ToLower() == username.ToLower() && x.Domain == domain)
            .OrderByDescending(x => x.FetchedUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (known is not null && DateTimeOffset.UtcNow - known.FetchedUtc < StaleAfter)
        {
            return known;
        }

        var actorUri = (await WebFingerAsync(username, domain, cancellationToken)).Uri;

        // A deleted account has no WebFinger either, so a stored one is asked for by its id.
        actorUri ??= known?.Uri;
        return actorUri is null ? null : await GetAsync(actorUri, refresh: true, cancellationToken);
    }

    // The actor a server gives for a handle of its own. Alone is whether that's all it gives, under that very name: Lemmy
    // gives a user and a community that have the same one. Answered is false when it may say something else in a while.
    private async Task<(string? Uri, bool Alone, bool Answered)> WebFingerAsync(string username, string domain, CancellationToken cancellationToken)
    {
        var answered = false;
        // Plain http is only tried for servers on the local network (development between instances).
        foreach (var scheme in options.Value.AllowLocalNetwork ? new[] { "https", "http" } : ["https"])
        {
            var webFinger = $"{scheme}://{domain}/.well-known/webfinger?resource={Uri.EscapeDataString($"acct:{username}@{domain}")}";
            var (fetched, status) = await FetchAsync(webFinger, "application/jrd+json, application/json", signed: false, cancellationToken);
            using var document = fetched;
            answered |= status is { } code && !MayChange(code);
            if (document is not null && SelfLinks(document.RootElement) is [var first, .. var more])
            {
                // Its domain can be another, for a server whose handles aren't on the host its actors are on.
                var subject = Text(document.RootElement, "subject") ?? string.Empty;
                return (first, more.All(x => x == first) && subject.StartsWith($"acct:{username}@", StringComparison.OrdinalIgnoreCase), true);
            }
        }

        return (null, false, answered);
    }

    // The id a server gives a stored actor's handle now, if that's the same kind of account for certain.
    private async Task<(string? Uri, bool Answered)> CurrentIdAsync(RemoteActor actor, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(WebFingerBudget);
        var (uri, alone, answered) = await WebFingerAsync(actor.Username, actor.Domain, budget.Token);
        return (alone ? uri : null, answered);
    }

    private static bool IsGroup(string type) => type == "Group";

    public async Task<RemoteActor?> GetAsync(string actorUri, bool refresh = false, CancellationToken cancellationToken = default)
    {
        var known = await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == actorUri, cancellationToken);
        if (known is not null && !refresh && DateTimeOffset.UtcNow - known.FetchedUtc < StaleAfter)
        {
            return await FinishOldIdsAsync(known, cancellationToken);
        }

        if (!Uri.TryCreate(actorUri, UriKind.Absolute, out var uri) || !AllowedScheme(uri))
        {
            return known;
        }

        var (fetched, status) = await FetchAsync(actorUri, ActivityJson, signed: options.Value.SignedFetch, cancellationToken);
        using var document = fetched;
        // As Mastodon does: only a 410 says the account was deleted. A 404 can be a server set up wrongly.
        if (known is not null && status == System.Net.HttpStatusCode.Gone)
        {
            // Servers also say it of an id they've replaced, and the account is what matters.
            var (replaced, settled) = await MoveToCurrentIdAsync(known, uri, cancellationToken);
            if (replaced is not null || !settled)
            {
                return replaced ?? known;
            }

            await RemoveAsync(db, known, cancellationToken);
            logger.LogInformation("Removed {Actor}: its server says it's gone", known.Uri);
            return null;
        }

        if (document is null)
        {
            return known;
        }

        // A key's own address, a profile page or an old address can answer with the actor. It's read again from its id,
        // which has to give the same id back.
        var source = document;
        JsonDocument? canonical = null;
        if (Text(document.RootElement, "id") is { } id && id != actorUri)
        {
            if (!InboundChecks.SameOrigin(id, actorUri) || !Uri.TryCreate(id, UriKind.Absolute, out var idUri) || !AllowedScheme(idUri))
            {
                return known;
            }

            canonical = await FetchJsonAsync(id, ActivityJson, signed: options.Value.SignedFetch, cancellationToken);
            if (canonical is null || Text(canonical.RootElement, "id") != id)
            {
                canonical?.Dispose();
                return known;
            }

            source = canonical;
        }

        using var second = canonical;
        var parsed = Parse(source.RootElement, uri);
        if (parsed is null)
        {
            return known;
        }

        if (known is not null && known.Uri != parsed.Uri)
        {
            // A server can lead a removed account's address to another one there, such as its own.
            if (!string.Equals(known.Username, parsed.Username, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation("{Old} answers with {Actor}, which has another name, so they're kept apart", known.Uri, parsed.Uri);
                return known;
            }

            // If it can't be done now, the old id is still stored and the next refresh tries again.
            if (!await MoveAsync(known.Uri, parsed, addressSays: true, cancellationToken))
            {
                return known;
            }

            return await MovedAsync(parsed, cancellationToken);
        }

        var actor = known ?? await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == parsed.Uri, cancellationToken);
        // Once a day at most, however often it's refreshed.
        var due = actor?.OldIdsDueUtc is not { } next || next <= DateTimeOffset.UtcNow;
        var others = due ? await OthersNamedAsync(parsed, cancellationToken) : [];
        var (inbox, sharedInbox) = (actor?.Inbox, actor?.SharedInbox);
        if (actor is null)
        {
            db.RemoteActors.Add(parsed);
            actor = parsed;
        }
        else
        {
            Copy(parsed, actor);
        }

        if (due)
        {
            actor.OldIdsDueUtc = NextOldIds(finished: others.Count == 0);
        }

        if ((string.IsNullOrEmpty(inbox) || inbox == actor.Inbox) && (string.IsNullOrEmpty(sharedInbox) || sharedInbox == actor.SharedInbox))
        {
            actor = await SaveAsync(actor, cancellationToken);
        }
        else
        {
            // Both or neither, and the actor before its deliveries, the order RemoteActorIds.MoveAsync takes them in.
            await using var transaction = db.Database.IsNpgsql() && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
            var before = db.ChangeTracker.Entries().Select(x => x.Entity).ToHashSet();
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                await RemoteActorIds.MoveInboxesAsync(db, inbox, sharedInbox, actor, options.Value.RelayInboxes, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                if (transaction is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }
            }
            catch (Exception ex)
            {
                // None of it was saved, and the caller may go on to save something else.
                foreach (var entry in db.ChangeTracker.Entries().Where(x => !before.Contains(x.Entity)).ToList())
                {
                    entry.State = EntityState.Detached;
                }

                db.Entry(actor).State = EntityState.Detached;
                if (transaction is null || ex is not DbUpdateConcurrencyException)
                {
                    throw;
                }

                // Another request has just stored the same, and moved the deliveries.
                await transaction.RollbackAsync(cancellationToken);
                if (await ReplacedByAsync(actor, cancellationToken) is not { } stored)
                {
                    throw;
                }

                actor = stored;
            }
        }

        await CustomEmojis.KeepAsync(db, parsed.Domain, parsed.EmojiTags, cancellationToken);
        return others.Count == 0 ? actor : await MoveFromOldIdsAsync(actor, others, cancellationToken);
    }

    // Saves the actor, and whatever else the caller has changed. If another request stored the actor first, or has just
    // removed this row for the one of an older id, gives the row there is now. What else there was to save is then still
    // to be saved.
    private async Task<RemoteActor> SaveAsync(RemoteActor actor, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return actor;
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.IsDuplicate())
        {
            if (await ReplacedByAsync(actor, cancellationToken) is not { } stored)
            {
                throw;
            }

            return stored;
        }
    }

    // The row stored for the actor, if that's another than this one, which this context then no longer holds.
    private async Task<RemoteActor?> ReplacedByAsync(RemoteActor actor, CancellationToken cancellationToken)
    {
        var (id, uri) = (actor.Id, actor.Uri);
        if (await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == uri && x.Id != id, cancellationToken) is not { } stored)
        {
            return null;
        }

        Release(actor, stored);
        return stored;
    }

    // For a row that's gone. What this context holds for it goes to the one that's kept first, as it has in the database,
    // or it would be removed along with it at the next save.
    private void Release(RemoteActor gone, RemoteActor? kept)
    {
        if (kept is not null)
        {
            Repoint(db.ChangeTracker.Entries<RemotePost>(), nameof(RemotePost.RemoteActorId));
            Repoint(db.ChangeTracker.Entries<RemoteFollow>(), nameof(RemoteFollow.RemoteActorId));
            Repoint(db.ChangeTracker.Entries<RemoteBoost>(), nameof(RemoteBoost.BoosterId));
        }

        db.Entry(gone).State = EntityState.Detached;

        void Repoint<T>(IEnumerable<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<T>> entries, string name)
            where T : class
        {
            foreach (var property in entries.Select(x => x.Property<Guid>(name)).Where(x => x.CurrentValue == gone.Id).ToList())
            {
                property.CurrentValue = kept.Id;
                if (property.EntityEntry.State != EntityState.Added)
                {
                    property.OriginalValue = kept.Id;
                    property.IsModified = false;
                }
            }
        }
    }

    private async Task<RemoteActor?> MovedAsync(RemoteActor parsed, CancellationToken cancellationToken)
    {
        await CustomEmojis.KeepAsync(db, parsed.Domain, parsed.EmojiTags, cancellationToken);
        return await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == parsed.Uri, cancellationToken);
    }

    // For an actor whose id is gone: moves it to the id its server gives for its handle now. Settled is false when that
    // isn't known yet, and null with true means the account is gone.
    private async Task<(RemoteActor? Actor, bool Settled)> MoveToCurrentIdAsync(RemoteActor known, Uri uri, CancellationToken cancellationToken)
    {
        var (current, answered) = await CurrentIdAsync(known, cancellationToken);
        if (current is null)
        {
            // Another row with its handle may be what it is now, so it's kept until the server says.
            return (null, answered || (await OthersNamedAsync(known, cancellationToken)).Count == 0);
        }

        if (current == known.Uri || !InboundChecks.SameOrigin(current, known.Uri))
        {
            return (null, true);
        }

        if (!Uri.TryCreate(current, UriKind.Absolute, out var currentUri) || !AllowedScheme(currentUri))
        {
            return (null, false);
        }

        var (document, status) = await FetchAsync(current, ActivityJson, signed: options.Value.SignedFetch, cancellationToken);
        using var fetched = document;
        if (document is null)
        {
            return (null, status == System.Net.HttpStatusCode.Gone);
        }

        var parsed = Parse(document.RootElement, uri);
        if (parsed is null || parsed.Uri != current || IsGroup(parsed.Type) != IsGroup(known.Type)
            // Names that differ only in case can be two accounts, and WebFinger may not tell them apart.
            || parsed.Username != known.Username)
        {
            return (null, true);
        }

        return await MoveAsync(known.Uri, parsed, addressSays: false, cancellationToken) ? (await MovedAsync(parsed, cancellationToken), true) : (null, false);
    }

    private static DateTimeOffset NextOldIds(bool finished) => DateTimeOffset.UtcNow + (finished ? StaleAfter : OldIdsRetry);

    // For an actor that needn't be fetched yet: looks for its old ids again if that couldn't be finished before.
    private async Task<RemoteActor?> FinishOldIdsAsync(RemoteActor actor, CancellationToken cancellationToken)
    {
        if (actor.OldIdsDueUtc is not { } due || due > DateTimeOffset.UtcNow)
        {
            return actor;
        }

        // Saved first, so that others asking for the actor meanwhile don't all do the same.
        var others = await OthersNamedAsync(actor, cancellationToken);
        actor.OldIdsDueUtc = NextOldIds(finished: others.Count == 0);
        actor = await SaveAsync(actor, cancellationToken);
        return others.Count == 0 ? actor : await MoveFromOldIdsAsync(actor, others, cancellationToken);
    }

    private sealed record OtherId(string Uri, string Username, string Type);

    private async Task<List<OtherId>> OthersNamedAsync(RemoteActor actor, CancellationToken cancellationToken)
    {
        var (username, domain, uri) = (actor.Username.ToLowerInvariant(), actor.Domain, actor.Uri);
        return await db.RemoteActors.AsNoTracking()
            .Where(x => x.Username.ToLower() == username && x.Domain == domain && x.Uri != uri)
            .OrderBy(x => x.OldIdAskedUtc != null)
            .ThenBy(x => x.OldIdAskedUtc)
            .ThenBy(x => x.FetchedUtc)
            .Select(x => new OtherId(x.Uri, x.Username, x.Type))
            .Take(MaxOldIds)
            .ToListAsync(cancellationToken);
    }

    // Where to ask about a stored id. One from when its server used http is asked over https, as every other fetch is; null
    // when that can't be done.
    private string? AddressOf(string id) => AddressOf(id, options.Value.AllowLocalNetwork);

    /// <summary>Where to ask for something with this id, or null. One that starts with http is asked for over https.</summary>
    internal static string? AddressOf(string id, bool allowHttp)
        => !Uri.TryCreate(id, UriKind.Absolute, out var uri) ? null
            : AllowedScheme(uri, allowHttp) ? id
            : uri.Scheme == Uri.UriSchemeHttp && uri.IsDefaultPort ? $"https://{uri.Host}{uri.PathAndQuery}"
            : null;

    // Saved before it's asked, and apart from what the caller is working on, so it counts even if there's no answer.
    private async Task KeepAskedAsync(string uri, CancellationToken cancellationToken)
    {
        await using var own = RemoteActorIds.NewContext(db);
        if (await own.RemoteActors.FirstOrDefaultAsync(x => x.Uri == uri, cancellationToken) is { } row)
        {
            row.OldIdAskedUtc = DateTimeOffset.UtcNow;
            await own.SaveChangesAsync(cancellationToken);
        }
    }

    // Moves an old id's things to the actor, which its server gives in its place. False when that failed. addressSays is whether
    // the old id's own address led to the new one, rather than only the handle.
    private async Task<bool> MoveAsync(string oldUri, RemoteActor actor, bool addressSays, CancellationToken cancellationToken)
    {
        var activityPub = new ActivityPubService(options);
        var configured = urls.BaseUrl is { } baseUrl ? Accounts.RequestFor(baseUrl) : null;
        RemoteActorIds.OldInboxes? inboxes;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                inboxes = await RemoteActorIds.MoveAsync(db, oldUri, actor, activityPub, configured, options.Value.RelayInboxes, addressSays, cancellationToken);
                break;
            }
            catch (DbUpdateException ex) when (ex.IsDuplicate() && attempt < 3)
            {
                // Another request stored the new id meanwhile: there are two rows to merge now.
            }
            catch (Exception ex) when (IsDatabaseError(ex))
            {
                logger.LogWarning(ex, "Moving {Old} to its new id {Actor} failed", oldUri, actor.Uri);
                return false;
            }
        }

        // Nothing is stored under the old id now, so nothing would bring these up again: this is done even if the request
        // is given up, and a conflict with something just saved is retried.
        using var after = new CancellationTokenSource(AfterMoveBudget);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await RemoteActorIds.MoveLateAsync(db, oldUri, actor.Uri, inboxes, activityPub, configured, after.Token);
                break;
            }
            catch (Exception ex) when (IsDatabaseError(ex) || ex is OperationCanceledException)
            {
                logger.LogWarning(ex, "Moving what was saved for {Old} while it moved to {Actor} failed (attempt {Attempt} of 3)", oldUri, actor.Uri, attempt);
                if (after.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        // It was done in another context, so what this one holds of the two is out of date, as are the aliases of accounts
        // here.
        var held = db.ChangeTracker.Entries<RemoteActor>().Where(x => x.Entity.Uri == oldUri || x.Entity.Uri == actor.Uri).ToList();
        var kept = await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == actor.Uri, CancellationToken.None);
        foreach (var entry in held)
        {
            if (entry.Entity.Id == kept?.Id)
            {
                await entry.ReloadAsync(CancellationToken.None);
                continue;
            }

            Release(entry.Entity, kept);
        }

        foreach (var entry in db.ChangeTracker.Entries<LocalUser>().Where(x => x.State == EntityState.Unchanged).ToList())
        {
            await entry.ReloadAsync(CancellationToken.None);
        }

        logger.LogInformation("{Old} is now {Actor}: its server gave it a new id", oldUri, actor.Uri);
        return true;

        static bool IsDatabaseError(Exception ex) => ex is DbUpdateException or System.Data.Common.DbException or InvalidOperationException;
    }

    // An actor with a new id usually turns up under it first, by signing something. Another row with the same handle
    // may be the old id. It is if the old address answers with the new id, or if the server gives the new id for the handle,
    // as Mastodon takes it too: some servers drop the old addresses. But the row's name may be out of date. If the old
    // address answers with another name, that's someone who gave this one up, and the two are kept apart. Any other answer
    // changes nothing, not even that it's gone, as a server may say of an id it has replaced. The actor itself has been
    // stored by now, so no failure here is the caller's.
    // Gives the row that's kept, which after a move is the old id's.
    private async Task<RemoteActor?> MoveFromOldIdsAsync(RemoteActor actor, List<OtherId> others, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(OldIdsBudget);
        var left = others.Count;
        try
        {
            var (current, answered) = await CurrentIdAsync(actor, budget.Token);
            foreach (var (other, username, type) in others)
            {
                await KeepAskedAsync(other, cancellationToken);
                var address = AddressOf(other);
                var (fetched, status) = address is null ? (null, null) : await FetchAsync(address, ActivityJson, signed: options.Value.SignedFetch, budget.Token);
                using var document = fetched;
                var addressSays = document is not null && Text(document.RootElement, "id") == actor.Uri;
                // Names that differ only in case can be two accounts, so then its address has to say.
                var handleSays = current == actor.Uri && username == actor.Username && IsGroup(type) == IsGroup(actor.Type)
                    && (document is null || Text(document.RootElement, "preferredUsername") == actor.Username);
                if (addressSays || handleSays)
                {
                    if (await MoveAsync(other, actor, addressSays, cancellationToken))
                    {
                        left--;
                    }
                }
                else if (address is null || (answered && status is not null && !MayChange(status.Value)))
                {
                    // It's left if there was no answer, or one that may be another in a while.
                    left--;
                }

                if (budget.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Looking for old ids of {Actor} failed", actor.Uri);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var kept = db.Entry(actor).State == EntityState.Detached
            ? await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == actor.Uri, cancellationToken)
            : actor;

        // Otherwise it's already due again soon.
        if (kept is not null && left == 0)
        {
            kept.OldIdsDueUtc = NextOldIds(finished: true);
            kept = await SaveAsync(kept, cancellationToken);
        }

        return kept;
    }

    public async Task<RemoteActor?> GetByKeyIdAsync(string keyId, bool refresh = false, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(keyId, UriKind.Absolute, out var keyUri))
        {
            return null;
        }

        if (!refresh)
        {
            // An actor can keep its key when its id changes: the row fetched last is the one in use. Any actor can name any
            // key as its own, so only those on the key's server count.
            var domain = keyUri.Authority.ToLowerInvariant();
            var known = await db.RemoteActors
                .Where(x => x.PublicKeyId == keyId && x.Domain == domain)
                .OrderByDescending(x => x.FetchedUtc)
                .FirstOrDefaultAsync(cancellationToken);
            if (known?.PublicKeyPem is not null && DateTimeOffset.UtcNow - known.FetchedUtc < StaleAfter)
            {
                return await FinishOldIdsAsync(known, cancellationToken);
            }
        }

        var actorUri = new UriBuilder(keyUri) { Fragment = string.Empty }.Uri.ToString();
        var actor = await GetAsync(actorUri, refresh: true, cancellationToken);
        return actor?.PublicKeyId == keyId ? actor : null;
    }

    public Task<bool> IsKnownAsync(string actorUri, CancellationToken cancellationToken = default)
        => db.RemoteActors.AnyAsync(x => x.Uri == actorUri, cancellationToken);

    /// <summary>
    /// Reads an actor document. Returns null unless it's an actor with an inbox whose id is on the host we
    /// fetched it from (so one server can't publish an actor for another).
    /// </summary>
    public static RemoteActor? Parse(JsonElement root, Uri fetchedFrom)
    {
        var id = Text(root, "id");
        var inbox = Text(root, "inbox");
        if (id is null || inbox is null || !Uri.TryCreate(id, UriKind.Absolute, out var idUri)
            || !string.Equals(idUri.Authority, fetchedFrom.Authority, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var type = Text(root, "type") ?? "Person";
        if (type is not ("Person" or "Service" or "Application" or "Group" or "Organization"))
        {
            return null;
        }

        string? keyId = null, keyPem = null;
        if (root.TryGetProperty("publicKey", out var key) && key.ValueKind == JsonValueKind.Object)
        {
            keyId = Text(key, "id");
            keyPem = Text(key, "publicKeyPem");
            var owner = Text(key, "owner");
            if (owner is not null && owner != id)
            {
                keyId = keyPem = null;
            }
        }

        var username = Text(root, "preferredUsername") ?? idUri.Segments.LastOrDefault()?.Trim('/') ?? "unknown";
        var summary = Limit(ActivityPubText.FromHtml(Text(root, "summary")), 2000) ?? string.Empty;
        return new RemoteActor
        {
            Uri = id,
            Type = type,
            Username = username,
            Domain = idUri.Authority.ToLowerInvariant(),
            DisplayName = Limit(Text(root, "name"), 200) is { Length: > 0 } name ? name : username,
            Summary = summary,
            // Actors have no Mention tags (Mastodon's carry only emoji), so the bio's mention links say who's meant.
            SummaryMentions = RemoteMentions.Of(root, id, idUri.Authority.ToLowerInvariant(), Text(root, "summary"), summary),
            AvatarUrl = HttpsUrl(LinkUrl(root, "icon")),
            HeaderUrl = HttpsUrl(LinkUrl(root, "image")),
            ProfileUrl = HttpsUrl(LinkUrl(root, "url")) ?? id,
            Inbox = inbox,
            SharedInbox = root.TryGetProperty("endpoints", out var endpoints) && endpoints.ValueKind == JsonValueKind.Object ? Text(endpoints, "sharedInbox") : null,
            FollowersUrl = Text(root, "followers"),
            OutboxUrl = Text(root, "outbox"),
            PublicKeyId = keyId,
            PublicKeyPem = keyPem,
            ManuallyApprovesFollowers = root.TryGetProperty("manuallyApprovesFollowers", out var locked) && locked.ValueKind == JsonValueKind.True,
            AlsoKnownAs = Ids(root, "alsoKnownAs"),
            MovedToUri = Ids(root, "movedTo").FirstOrDefault(),
            FetchedUtc = DateTimeOffset.UtcNow,
            EmojiTags = CustomEmojis.TagsOf(root)
        };
    }

    /// <summary>The actor URL in a WebFinger document: the self link of an ActivityPub type.</summary>
    public static string? SelfLink(JsonElement root) => SelfLinks(root).FirstOrDefault();

    private static List<string> SelfLinks(JsonElement root)
    {
        var found = new List<string>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return found;
        }

        foreach (var link in links.EnumerateArray())
        {
            var type = InboundChecks.Text(link, "type") ?? string.Empty;
            if (InboundChecks.Text(link, "href") is { } href && InboundChecks.Text(link, "rel") == "self" && (type.StartsWith("application/activity+json", StringComparison.Ordinal) || type.StartsWith("application/ld+json", StringComparison.Ordinal)))
            {
                found.Add(href);
            }
        }

        return found;
    }

    public async Task<JsonDocument?> FetchObjectAsync(string uri, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var target) || !AllowedScheme(target))
        {
            return null;
        }

        return await FetchJsonAsync(target.ToString(), ActivityJson, options.Value.SignedFetch, cancellationToken);
    }

    public async Task<bool> IsGoneAsync(string uri, CancellationToken cancellationToken = default) => await WhetherGoneAsync(uri, cancellationToken) == true;

    public async Task<bool?> WhetherGoneAsync(string uri, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var target) || !AllowedScheme(target))
        {
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.TryAddWithoutValidation("Accept", ActivityJson);
            if (options.Value.SignedFetch)
            {
                await SignAsync(request, target, cancellationToken);
            }

            using var response = await httpClientFactory.CreateClient(FederationNetwork.FetchClient).SendAsync(request, cancellationToken);
            // Only its own server can say so, not one it redirects to.
            if (!AnsweredBy(target, response))
            {
                return false;
            }

            if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
            {
                return true;
            }

            if (!response.IsSuccessStatusCode)
            {
                return (int)response.StatusCode is 408 or 429 or >= 500 ? null : false;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() == "Tombstone";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            logger.LogInformation(ex, "Checking whether {Url} is gone failed", uri);
            return ex is HttpRequestException or TaskCanceledException ? null : false;
        }
    }

    public async Task<string?> FetchFeedAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || !AllowedScheme(target))
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.TryAddWithoutValidation("Accept", "application/atom+xml");
            using var response = await httpClientFactory.CreateClient(FederationNetwork.FetchClient).SendAsync(request, cancellationToken);
            var type = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (!response.IsSuccessStatusCode || !type.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogInformation(ex, "Fetching the feed {Url} failed", url);
            return null;
        }
    }

    private bool AllowedScheme(Uri uri) => AllowedScheme(uri, options.Value.AllowLocalNetwork);

    private static bool AllowedScheme(Uri uri, bool allowHttp) => uri.Scheme == Uri.UriSchemeHttps || (allowHttp && uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>
    /// Removes a stored actor with everything of theirs: posts, boosts, follows in either direction, comments and
    /// likes. Blocks and reports of the account stay.
    /// </summary>
    public static async Task RemoveAsync(AppDbContext db, RemoteActor actor, CancellationToken cancellationToken = default)
    {
        await RemotePosts.ForgetAccountAsync(db, actor.Uri, cancellationToken);
        db.Comments.RemoveRange(db.Comments.Where(x => x.RemoteActorId == actor.Uri));
        db.LikeActivities.RemoveRange(db.LikeActivities.Where(x => x.RemoteActorId == actor.Uri));
        db.AnnounceActivities.RemoveRange(db.AnnounceActivities.Where(x => x.RemoteActorId == actor.Uri));
        db.RemoteActors.Remove(actor);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<JsonDocument?> FetchJsonAsync(string url, string accept, bool signed, CancellationToken cancellationToken)
        => (await FetchAsync(url, accept, signed, cancellationToken)).Document;

    // A server that's busy or in trouble may say something else in a while.
    private static bool MayChange(System.Net.HttpStatusCode status)
        => status is System.Net.HttpStatusCode.TooManyRequests or >= System.Net.HttpStatusCode.InternalServerError;

    // The status is null when the server gave no answer, and "misdirected" when another one did.
    private async Task<(JsonDocument? Document, System.Net.HttpStatusCode? Status)> FetchAsync(string url, string accept, bool signed, CancellationToken cancellationToken)
    {
        try
        {
            var target = new Uri(url);
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            if (signed)
            {
                await SignAsync(request, target, cancellationToken);
            }

            using var response = await httpClientFactory.CreateClient(FederationNetwork.FetchClient).SendAsync(request, cancellationToken);
            // Another server's answer says nothing about an ActivityPub object, not even that it's gone. WebFinger may be
            // answered by another host.
            if (accept == ActivityJson && !AnsweredBy(target, response))
            {
                logger.LogInformation("Fetching {Url} was answered by another server, {Host}", url, response.RequestMessage?.RequestUri?.Authority);
                return (null, MayChange(response.StatusCode) ? response.StatusCode : System.Net.HttpStatusCode.MisdirectedRequest);
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("Fetching {Url} returned HTTP {Status}", url, (int)response.StatusCode);
                return (null, response.StatusCode);
            }

            // An ActivityPub object has to be served as one. WebFinger has a type of its own.
            if (accept == ActivityJson && !IsActivityJson(response.Content.Headers.ContentType))
            {
                logger.LogInformation("Fetching {Url} gave {ContentType}, not an ActivityPub type", url, response.Content.Headers.ContentType);
                return (null, response.StatusCode);
            }

            return (InboundChecks.ParseObject(await response.Content.ReadAsStringAsync(cancellationToken)), response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            logger.LogInformation(ex, "Fetching {Url} failed", url);
            return (null, null);
        }
    }

    // Redirects are followed, so the host that answered may not be the one asked.
    private static bool AnsweredBy(Uri target, HttpResponseMessage response)
        => string.Equals((response.RequestMessage?.RequestUri ?? target).Authority, target.Authority, StringComparison.OrdinalIgnoreCase);

    /// <summary>The two types ActivityPub objects are served as: activity+json, or ld+json with the ActivityStreams profile.</summary>
    public static bool IsActivityJson(System.Net.Http.Headers.MediaTypeHeaderValue? type)
    {
        if (string.Equals(type?.MediaType, "application/activity+json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A profile can list several, separated by spaces.
        return string.Equals(type?.MediaType, "application/ld+json", StringComparison.OrdinalIgnoreCase)
            && type!.Parameters.Any(x => string.Equals(x.Name, "profile", StringComparison.OrdinalIgnoreCase)
                && (x.Value ?? string.Empty).Trim('"').Split(' ').Contains(ActivityPubJson.ActivityStreams));
    }

    // Signed as the instance actor (/actor). Needs a public address for the key id: the configured base URL
    // or the current request's. Without either (a background job with no base URL) the fetch goes unsigned.
    private async Task SignAsync(HttpRequestMessage request, Uri target, CancellationToken cancellationToken)
    {
        var httpRequest = httpContextAccessor.HttpContext?.Request;
        var baseUrl = urls.BaseUrl ?? (httpRequest is null ? null : urls.Base(httpRequest));
        if (baseUrl is null)
        {
            return;
        }

        var key = await instanceActor.GetKeyAsync(cancellationToken);

        var host = target.IsDefaultPort ? target.Host : $"{target.Host}:{target.Port}";
        var date = DateTimeOffset.UtcNow.ToString("R");
        request.Headers.TryAddWithoutValidation("Date", date);
        request.Headers.TryAddWithoutValidation("Signature",
            signatures.SignGet(key.PrivateKeyPem, target.PathAndQuery, host, date, $"{baseUrl}{InstanceActor.Path}#main-key"));
    }

    internal static void Copy(RemoteActor from, RemoteActor to)
    {
        to.Type = from.Type;
        to.Username = from.Username;
        to.Domain = from.Domain;
        to.DisplayName = from.DisplayName;
        to.Summary = from.Summary;
        to.SummaryMentions = from.SummaryMentions;
        to.AvatarUrl = from.AvatarUrl;
        to.HeaderUrl = from.HeaderUrl;
        to.ProfileUrl = from.ProfileUrl;
        to.Inbox = from.Inbox;
        to.SharedInbox = from.SharedInbox;
        to.FollowersUrl = from.FollowersUrl;
        to.OutboxUrl = from.OutboxUrl;
        to.PublicKeyId = from.PublicKeyId;
        to.PublicKeyPem = from.PublicKeyPem;
        to.ManuallyApprovesFollowers = from.ManuallyApprovesFollowers;
        to.AlsoKnownAs = from.AlsoKnownAs;
        to.MovedToUri = from.MovedToUri ?? to.MovedToUri;
        to.FetchedUtc = from.FetchedUtc;
    }

    // alsoKnownAs and movedTo: an id, an object with one, or an array of either. At most 20, absolute https or http.
    private static List<string> Ids(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return [];
        }

        var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];
        return items
            .Select(x => x.ValueKind switch
            {
                JsonValueKind.String => x.GetString(),
                JsonValueKind.Object => Text(x, "id"),
                _ => null
            })
            .Where(x => Uri.TryCreate(x, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) && x!.Length <= 2048)
            .Select(x => x!)
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToList();
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    // icon and url can be a string, a Link/Image object, or an array of either.
    private static string? LinkUrl(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }

        var first = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().FirstOrDefault() : value;
        return first.ValueKind switch
        {
            JsonValueKind.String => first.GetString(),
            JsonValueKind.Object => Text(first, "url") ?? Text(first, "href") ?? (first.TryGetProperty("url", out var inner) ? LinkUrl(first, "url") : null),
            _ => null
        };
    }

    // Avatars and profile links end up in <img src> and <a href>, so only web URLs are kept.
    private static string? HttpsUrl(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri.ToString() : null;

    private static string? Limit(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];

    [System.Text.RegularExpressions.GeneratedRegex(@"^[a-z0-9-]+(\.[a-z0-9-]+)*(:\d{1,5})?$")]
    private static partial System.Text.RegularExpressions.Regex HostPattern();
}
