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
    /// <paramref name="known"/> aren't looked up again.
    /// </summary>
    Task<List<PostMention>> ResolveAsync(HttpRequest request, ImagePost post, IReadOnlyCollection<PostMention> known, CancellationToken cancellationToken = default);

    /// <summary>The same for <paramref name="text"/> that anyone may see: a comment on a public post, or a bio.</summary>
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

    public Task<List<PostMention>> ResolveAsync(HttpRequest request, ImagePost post, IReadOnlyCollection<PostMention> known, CancellationToken cancellationToken = default)
        => ResolveAsync(request, post.Caption, uri => InboundChecks.CanSeeAsync(db, post, uri, cancellationToken), known, cancellationToken);

    public Task<List<PostMention>> ResolveAsync(HttpRequest request, string text, IReadOnlyCollection<PostMention> known, CancellationToken cancellationToken = default)
        => ResolveAsync(request, text, _ => Task.FromResult(true), known, cancellationToken);

    // maySee says whether a remote actor, by its id, may see the text.
    private async Task<List<PostMention>> ResolveAsync(HttpRequest request, string text, Func<string, Task<bool>> maySee, IReadOnlyCollection<PostMention> known, CancellationToken cancellationToken)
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
                    : await RemoteAsync(handle, parts[0], parts[1], budget.Token, cancellationToken);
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
        catch (Exception ex) when (ex is DbUpdateException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Out of time, or the actor was stored by another request at the same moment. What's half stored must not
            // be saved along with the post or comment.
            foreach (var entry in db.ChangeTracker.Entries<RemoteActor>().Where(x => x.State is EntityState.Added or EntityState.Modified).ToList())
            {
                entry.State = EntityState.Detached;
            }

            logger.LogInformation(ex, "Looking up the mentioned account @{Handle} failed", written);
            return null;
        }
    }
}
