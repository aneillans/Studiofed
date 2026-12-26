using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>Finds the accounts a caption, a comment or a bio mentions, so it can link, address and reach them.</summary>
public interface IMentions
{
    /// <summary>
    /// The accounts mentioned in <paramref name="post"/>'s caption: @name for people here, @name@server for anyone.
    /// Handles that can't be found, or that are blocked, are left out and stay plain text. A followers-only post
    /// only mentions remote accounts that follow its owner, since nobody else may see it. Those in
    /// <paramref name="known"/> aren't looked up again. Without <paramref name="lookUp"/> no other server is asked, so the
    /// remote ones are only those in <paramref name="known"/>.
    /// </summary>
    Task<List<PostMention>> ResolveAsync(HttpRequest request, ImagePost post, IReadOnlyCollection<PostMention> known, bool lookUp = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Mentions found a moment ago, with the id and inbox of any account whose server has given it new ones since. On
    /// Postgres they stay the same until the caller's transaction ends; call it before holding the post, the order
    /// <see cref="RemoteActorIds.MoveAsync"/> takes them in. The default (for test doubles) gives them back as they are.
    /// </summary>
    Task<List<PostMention>> HoldAsync(IReadOnlyCollection<PostMention> found, CancellationToken cancellationToken = default) => Task.FromResult(found.ToList());

    /// <summary>
    /// Mentions stored with a post, with the inboxes their accounts have now. Holds nothing, so it can be called with the
    /// post held. The default (for test doubles) gives them back as they are.
    /// </summary>
    Task<List<PostMention>> WithInboxesAsync(IReadOnlyCollection<PostMention> stored, CancellationToken cancellationToken = default) => Task.FromResult(stored.ToList());

    /// <summary>The accounts mentioned in <paramref name="text"/> that anyone may see: a comment on a public post, or a bio.</summary>
    Task<List<PostMention>> ResolveAsync(HttpRequest request, string text, IReadOnlyCollection<PostMention> known, CancellationToken cancellationToken = default);
}

public sealed partial class Mentions(AppDbContext db, IRemoteActors remoteActors, PublicUrls urls, ILogger<Mentions> logger) : IMentions
{
    public const int MaxMentions = 10;

    // Lookups hold up publishing, so servers that don't answer get this long between them.
    private static readonly TimeSpan LookupBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// @name or @name@server, where the server has a dot and a full stop ending the sentence stays out. Not inside
    /// words, email addresses or links. The app's LinkedText follows the same rule.
    /// </summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}_/=.@-])@(?:(?<full>[A-Za-z0-9_]+(?:[.-]+[A-Za-z0-9_]+)*@(?:[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\.)+[A-Za-z][A-Za-z0-9-]*[A-Za-z0-9])(?![\p{L}\p{N}_@])|(?<name>[A-Za-z0-9_]+)(?![\p{L}\p{N}_@]|[.-]+[\p{L}\p{N}_]))")]
    public static partial Regex Pattern();

    /// <summary>What <see cref="PostMention.Written"/> holds for a match of <see cref="Pattern"/>.</summary>
    public static string Written(Match match) => match.Value[1..].ToLowerInvariant();

    public Task<List<PostMention>> ResolveAsync(HttpRequest request, ImagePost post, IReadOnlyCollection<PostMention> known, bool lookUp = true, CancellationToken cancellationToken = default)
        => ResolveAsync(request, post.Caption, uri => InboundChecks.CanSeeAsync(db, post, uri, cancellationToken), known, lookUp, cancellationToken);

    public Task<List<PostMention>> ResolveAsync(HttpRequest request, string text, IReadOnlyCollection<PostMention> known, CancellationToken cancellationToken = default)
        => ResolveAsync(request, text, _ => Task.FromResult(true), known, true, cancellationToken);

    public async Task<List<PostMention>> HoldAsync(IReadOnlyCollection<PostMention> found, CancellationToken cancellationToken = default)
    {
        var uris = found.Where(x => x.Inbox is not null).Select(x => x.Uri).Distinct().ToArray();
        if (uris.Length == 0)
        {
            return [.. found];
        }

        var actors = db.Database.IsNpgsql()
            ? await db.RemoteActors.FromSql($"""SELECT * FROM "RemoteActors" WHERE "Uri" = ANY({uris}) ORDER BY "Id" FOR SHARE""").AsNoTracking().ToListAsync(cancellationToken)
            : await db.RemoteActors.AsNoTracking().Where(x => uris.Contains(x.Uri)).ToListAsync(cancellationToken);
        var held = new List<PostMention>();
        foreach (var mention in found)
        {
            var actor = mention.Inbox is null ? null : actors.FirstOrDefault(x => x.Uri == mention.Uri) ?? await RenamedAsync(mention, cancellationToken);
            held.Add(actor is null || string.IsNullOrWhiteSpace(actor.Inbox) ? mention : mention with { Uri = actor.Uri, Url = actor.ProfileUrl ?? actor.Uri, Inbox = actor.Inbox });
        }

        return held;
    }

    public async Task<List<PostMention>> WithInboxesAsync(IReadOnlyCollection<PostMention> stored, CancellationToken cancellationToken = default)
    {
        var uris = stored.Where(x => x.Inbox is not null).Select(x => x.Uri).Distinct().ToArray();
        var inboxes = uris.Length == 0
            ? []
            : await db.RemoteActors.AsNoTracking().Where(x => uris.Contains(x.Uri) && x.Inbox != "").ToDictionaryAsync(x => x.Uri, x => x.Inbox, cancellationToken);
        return [.. stored.Select(x => x.Inbox is not null && inboxes.TryGetValue(x.Uri, out var inbox) ? x with { Inbox = inbox } : x)];
    }

    // An account that isn't stored under its id any more, by its handle.
    private async Task<RemoteActor?> RenamedAsync(PostMention mention, CancellationToken cancellationToken)
    {
        if (mention.Written.Split('@') is not [var name, var server])
        {
            return null;
        }

        var ids = await db.RemoteActors.Where(x => x.Username.ToLower() == name && x.Domain == server)
            .OrderByDescending(x => x.FetchedUtc).Select(x => x.Id).Take(1).ToListAsync(cancellationToken);
        return ids is [var id] ? await RemoteActorIds.HoldActorAsync(db, id, cancellationToken) : null;
    }

    // maySee says whether a remote actor, by its id, may see the text.
    private async Task<List<PostMention>> ResolveAsync(HttpRequest request, string text, Func<string, Task<bool>> maySee, IReadOnlyCollection<PostMention> known, bool lookUp, CancellationToken cancellationToken)
    {
        var found = new List<PostMention>();
        var written = Pattern().Matches(text).Select(Written).Distinct().Take(MaxMentions).ToList();
        if (written.Count == 0)
        {
            return found;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(LookupBudget);
        foreach (var handle in written)
        {
            var parts = handle.Split('@');
            var mention = parts.Length == 1 || urls.IsLocalHost(parts[1], request)
                ? await LocalAsync(request, handle, parts[0], cancellationToken)
                : known.FirstOrDefault(x => x.Written == handle && x.Inbox is not null) is { } before
                    ? before with { Former = false }
                    : lookUp ? await RemoteAsync(handle, parts[0], parts[1], budget.Token, cancellationToken) : null;
            if (mention is not null
                && (mention.Inbox is null || (!await InboundChecks.IsBlockedAsync(db, mention.Uri, cancellationToken) && await maySee(mention.Uri))))
            {
                found.Add(mention);
            }
        }

        return found;
    }

    private async Task<PostMention?> LocalAsync(HttpRequest request, string written, string name, CancellationToken cancellationToken)
    {
        var username = await db.LocalUsers.AsNoTracking().Where(x => x.Username.ToLower() == name).Select(x => x.Username).FirstOrDefaultAsync(cancellationToken);
        return username is null
            ? null
            : new PostMention(written, $"@{username}@{urls.HandleDomain(request)}", urls.Absolute(request, $"/users/{username}"), urls.Absolute(request, $"/@{username}"), null);
    }

    private async Task<PostMention?> RemoteAsync(string written, string name, string server, CancellationToken budget, CancellationToken cancellationToken)
    {
        // A suspended server isn't contacted at all.
        if (await DomainBlocks.IsSuspendedAsync(db, server, cancellationToken))
        {
            return null;
        }

        try
        {
            var actor = await remoteActors.ResolveHandleAsync(name, server, budget);
            return actor is null || string.IsNullOrWhiteSpace(actor.Inbox)
                ? null
                : new PostMention(written, $"@{written}", actor.Uri, actor.ProfileUrl ?? actor.Uri, actor.Inbox);
        }
        catch (Exception ex) when ((IsDatabaseError(ex) || ex is OperationCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            // Out of time, or another request was storing the actor at the same moment. What's half stored must not be saved
            // along with the post or comment.
            foreach (var entry in db.ChangeTracker.Entries<RemoteActor>().Where(x => x.State is EntityState.Added or EntityState.Modified).ToList())
            {
                entry.State = EntityState.Detached;
            }

            logger.LogInformation(ex, "Looking up the mentioned account @{Handle} failed", written);
            return null;
        }

        // EF wraps what may go away by itself, such as a deadlock, in an InvalidOperationException.
        static bool IsDatabaseError(Exception ex)
            => ex is DbUpdateException or DbException or InvalidOperationException { InnerException: DbUpdateException or DbException };
    }
}
