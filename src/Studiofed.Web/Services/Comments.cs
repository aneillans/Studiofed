using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

/// <summary>What a comment replies to, as its Note and its deliveries need it.</summary>
/// <param name="Uri">The post's ActivityPub id.</param>
/// <param name="AuthorUri">The post author's actor id.</param>
/// <param name="AuthorHandle">The author as @user@server, for the Note's Mention.</param>
/// <param name="AuthorInbox">A remote author's inbox; null when the post is ours.</param>
/// <param name="Visibility">Who can see the post, which decides who the comment is addressed to.</param>
/// <param name="PageUrl">The post's page here, given as the Note's url; null for a remote post.</param>
public sealed record CommentParent(string Uri, string AuthorUri, string AuthorHandle, string? AuthorInbox, PostVisibility Visibility, string? PageUrl);

/// <summary>A comment as it's shown: who wrote it (and, for a local author, their user id) and what they said.</summary>
public sealed record CommentView(
    Guid Id,
    AccountSummary Author,
    Guid? AuthorUserId,
    string Content,
    string? Url,
    DateTimeOffset CreatedUtc,
    string? ContentWarning = null,
    IReadOnlyList<EmojiView>? Emojis = null);

/// <summary>
/// Comments on local posts and on posts kept from other servers. A local user's comment is a Note replying to the
/// post, sent to its author's inbox (when remote) and, on public and unlisted posts, to the commenter's followers and
/// the people it mentions;
/// removing it sends a Delete the same way. Replies from other servers are stored when they reply to a post here or
/// a stored remote post.
/// </summary>
public interface IComments
{
    Task<CommentView> AddAsync(HttpRequest request, AuthUser author, ImagePost post, string content, string? contentWarning = null, CancellationToken cancellationToken = default);

    /// <summary>Comments on a remote post. <paramref name="post"/> needs its RemoteActor loaded.</summary>
    Task<CommentView> AddToRemoteAsync(HttpRequest request, AuthUser author, RemotePost post, string content, string? contentWarning = null, CancellationToken cancellationToken = default);

    /// <summary>A local post's comments, oldest first, leaving out blocked accounts and servers.</summary>
    Task<IReadOnlyList<CommentView>> ListAsync(HttpRequest request, Guid postId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CommentView>> ListForRemoteAsync(HttpRequest request, Guid remotePostId, CancellationToken cancellationToken = default);

    /// <summary>A comment with its author and post (and the post's owner or remote author), untracked.</summary>
    Task<Comment?> FindAsync(Guid id, CancellationToken cancellationToken = default);

    CommentParent ParentOf(HttpRequest request, Comment comment);

    /// <summary>Removes a comment found with <see cref="FindAsync"/>; a local author's comment is deleted remotely too.</summary>
    Task DeleteAsync(HttpRequest request, Comment comment, CancellationToken cancellationToken = default);

    Task<int> CountAsync(Guid postId, CancellationToken cancellationToken = default);

    /// <summary>The ids of a local post's comments, oldest first, for its replies collection.</summary>
    Task<IReadOnlyList<string>> ListUrisAsync(Guid postId, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a Create of a reply to a known post, an Update or Delete of a stored remote comment, or an actor's
    /// Delete of their own account, delivered to any inbox and signed by its actor. Anything else is ignored.
    /// </summary>
    Task HandleAsync(HttpRequest request, JsonElement activity, CancellationToken cancellationToken = default);
}

public sealed class Comments(
    AppDbContext db,
    IActivityPubService activityPub,
    IActivityRepository activities,
    PublicUrls urls,
    IMentions mentions,
    ILogger<Comments> logger) : IComments
{
    /// <summary>A post shows at most this many comments.</summary>
    public const int MaxListed = 1000;

    public async Task<CommentView> AddAsync(HttpRequest request, AuthUser author, ImagePost post, string content, string? contentWarning = null, CancellationToken cancellationToken = default)
    {
        var comment = await SaveAsync(request, author, content, contentWarning, c => c.PostId = post.Id, post.Visibility, cancellationToken);
        await QueueAsync(request, author.Username, author.Id, comment, ParentOf(request, post), delete: false, cancellationToken);
        return await LocalViewAsync(request, comment, author.Id, cancellationToken);
    }

    public async Task<CommentView> AddToRemoteAsync(HttpRequest request, AuthUser author, RemotePost post, string content, string? contentWarning = null, CancellationToken cancellationToken = default)
    {
        var comment = await SaveAsync(request, author, content, contentWarning, c => c.RemotePostId = post.Id, VisibilityOf(post.Visibility), cancellationToken);
        await QueueAsync(request, author.Username, author.Id, comment, ParentOf(post), delete: false, cancellationToken);
        return await LocalViewAsync(request, comment, author.Id, cancellationToken);
    }

    public Task<IReadOnlyList<CommentView>> ListAsync(HttpRequest request, Guid postId, CancellationToken cancellationToken = default)
        => ViewsAsync(request, db.Comments.Where(x => x.PostId == postId), cancellationToken);

    public Task<IReadOnlyList<CommentView>> ListForRemoteAsync(HttpRequest request, Guid remotePostId, CancellationToken cancellationToken = default)
        => ViewsAsync(request, db.Comments.Where(x => x.RemotePostId == remotePostId), cancellationToken);

    public async Task<Comment?> FindAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var comment = await db.Comments.AsNoTracking()
            .Include(x => x.LocalUser)
            .Include(x => x.Post).ThenInclude(p => p!.Owner)
            .Include(x => x.RemotePost).ThenInclude(p => p!.RemoteActor)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        await CustomEmojis.AttachAsync(db, [comment], cancellationToken);
        return comment;
    }

    public CommentParent ParentOf(HttpRequest request, Comment comment)
        => comment.Post is { } post ? ParentOf(request, post) : ParentOf(comment.RemotePost!);

    public async Task DeleteAsync(HttpRequest request, Comment comment, CancellationToken cancellationToken = default)
    {
        var stored = await db.Comments.FirstOrDefaultAsync(x => x.Id == comment.Id, cancellationToken);
        if (stored is null)
        {
            return;
        }

        db.Comments.Remove(stored);
        await db.SaveChangesAsync(cancellationToken);

        // A remote author's comment can only be taken down here; their own server keeps it.
        if (comment.LocalUser is { } author)
        {
            await QueueAsync(request, author.Username, author.Id, comment, ParentOf(request, comment), delete: true, cancellationToken);
        }
    }

    public async Task<int> CountAsync(Guid postId, CancellationToken cancellationToken = default)
        => (await LoadVisibleAsync(db.Comments.Where(x => x.PostId == postId), cancellationToken)).Count;

    public async Task<IReadOnlyList<string>> ListUrisAsync(Guid postId, int limit, CancellationToken cancellationToken = default)
        => (await LoadVisibleAsync(db.Comments.Where(x => x.PostId == postId), cancellationToken)).Take(limit).Select(x => x.Uri).ToList();

    public async Task HandleAsync(HttpRequest request, JsonElement activity, CancellationToken cancellationToken = default)
    {
        var actor = InboxTrust.ActorOf(activity);
        if (actor is null)
        {
            return;
        }

        switch (InboundChecks.Text(activity, "type"))
        {
            case "Create":
                await StoreAsync(request, actor, activity, cancellationToken);
                break;
            case "Update":
                await EditAsync(actor, activity, cancellationToken);
                break;
            case "Delete":
                await RemoveAsync(actor, activity, cancellationToken);
                break;
        }
    }

    private async Task<Comment> SaveAsync(HttpRequest request, AuthUser author, string content, string? contentWarning, Action<Comment> attach, PostVisibility visibility, CancellationToken cancellationToken)
    {
        var comment = new Comment
        {
            LocalUserId = author.Id,
            Content = content.Trim(),
            ContentWarning = string.IsNullOrWhiteSpace(contentWarning) ? null : contentWarning.Trim()
        };
        comment.Uri = urls.Absolute(request, $"/users/{author.Username}/comments/{comment.Id}");
        attach(comment);
        // On a restricted post the comment goes to nobody but the post's author, so mentions stay plain text.
        if (visibility.IsLinkReadable())
        {
            comment.Mentions = await mentions.ResolveAsync(request, comment.Content, [], cancellationToken);
        }

        db.Comments.Add(comment);
        await db.SaveChangesAsync(cancellationToken);
        await CustomEmojis.AttachAsync(db, [comment], cancellationToken);
        return comment;
    }

    private CommentParent ParentOf(HttpRequest request, ImagePost post)
    {
        var owner = post.Owner!.Username;
        return new CommentParent(
            urls.PostId(request, post),
            urls.Absolute(request, $"/users/{owner}"),
            $"@{owner}@{urls.HandleDomain(request)}",
            null,
            post.Visibility,
            urls.Absolute(request, $"/photo/{post.Id}"));
    }

    private static CommentParent ParentOf(RemotePost post)
    {
        var author = post.RemoteActor!;
        return new CommentParent(post.Uri, author.Uri, author.Handle, author.Inbox, VisibilityOf(post.Visibility), null);
    }

    private static PostVisibility VisibilityOf(RemotePostVisibility visibility) => visibility switch
    {
        RemotePostVisibility.Public => PostVisibility.Public,
        RemotePostVisibility.Unlisted => PostVisibility.Unlisted,
        _ => PostVisibility.FollowersOnly
    };

    // The remote post's author and the people mentioned, and the commenter's remote followers when the post is public or
    // unlisted.
    private async Task QueueAsync(HttpRequest request, string username, Guid authorId, Comment comment, CommentParent parent, bool delete, CancellationToken cancellationToken)
    {
        var inboxes = new List<string>();
        if (!string.IsNullOrWhiteSpace(parent.AuthorInbox))
        {
            inboxes.Add(parent.AuthorInbox);
        }

        inboxes.AddRange(comment.Mentions.Select(x => x.Inbox).OfType<string>());

        if (parent.Visibility is PostVisibility.Public or PostVisibility.Unlisted)
        {
            inboxes.AddRange(await db.FollowRequests.AsNoTracking()
                .Where(x => x.LocalUserId == authorId && x.FollowerUserId == null && x.Approved && !x.Rejected && x.RemoteInbox != "")
                .Select(x => x.RemoteInbox)
                .ToListAsync(cancellationToken));
        }

        if (inboxes.Count == 0)
        {
            return;
        }

        var type = delete ? "Delete" : "Create";
        var payload = JsonSerializer.Serialize(delete
            ? activityPub.BuildDeleteCommentActivity(request, username, comment, parent)
            : activityPub.BuildCreateCommentActivity(request, username, comment, parent));

        foreach (var inbox in inboxes.Distinct())
        {
            await activities.AddOutboundAsync(new FederatedActivity
            {
                ActivityId = $"{comment.Uri}#{type.ToLowerInvariant()}/{Guid.NewGuid():N}",
                Username = username,
                Type = type,
                PayloadJson = payload,
                Direction = ActivityDirection.Outbound,
                DestinationInbox = inbox
            }, cancellationToken);
        }
    }

    private async Task StoreAsync(HttpRequest request, string actor, JsonElement activity, CancellationToken cancellationToken)
    {
        if (!activity.TryGetProperty("object", out var obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var id = InboundChecks.Text(obj, "id");
        var inReplyTo = InboundChecks.IdOf(obj, "inReplyTo");
        // The reply must be the actor's own, hosted on their server.
        if (id is not { Length: <= 2048 } || inReplyTo is null
            || InboundChecks.IdOf(obj, "attributedTo") != actor
            || !InboundChecks.SameOrigin(id, actor))
        {
            return;
        }

        var content = ContentOf(obj);
        if (content.Length == 0
            || await db.Comments.AnyAsync(x => x.Uri == id, cancellationToken)
            || await InboundChecks.IsBlockedAsync(db, actor, cancellationToken))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var comment = new Comment
        {
            Uri = id,
            RemoteActorId = actor,
            Url = WebUrl(InboundChecks.Text(obj, "url")),
            Content = content,
            ContentWarning = WarningOf(obj),
            CreatedUtc = InboundChecks.TimeOr(obj, "published", now)
        };

        if (await InboundChecks.LocalPostIdAsync(db, urls, inReplyTo, request, cancellationToken) is { } postId)
        {
            var post = await db.ImagePosts.AsNoTracking().Include(x => x.Owner).FirstOrDefaultAsync(x => x.Id == postId, cancellationToken);
            if (post is null
                || !await InboundChecks.CanSeeAsync(db, post, actor, cancellationToken)
                || !Shown(obj, activity, post.Visibility, urls.Absolute(request, $"/users/{post.Owner!.Username}")))
            {
                return;
            }

            comment.PostId = post.Id;
        }
        else
        {
            var post = await db.RemotePosts.AsNoTracking().Include(x => x.RemoteActor).FirstOrDefaultAsync(x => x.Uri == inReplyTo, cancellationToken);
            if (post is null || !Shown(obj, activity, VisibilityOf(post.Visibility), post.RemoteActor!.Uri))
            {
                return;
            }

            comment.RemotePostId = post.Id;
        }

        db.Comments.Add(comment);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await CustomEmojis.KeepAsync(db, CustomEmojis.DomainOf(actor), CustomEmojis.TagsOf(obj), cancellationToken);
            logger.LogInformation("Stored comment {CommentUri} from {Actor}", id, actor);
        }
        catch (DbUpdateException)
        {
            // The same reply arrived through another inbox at the same moment; the other copy won.
            db.ChangeTracker.Clear();
        }
    }

    // A comment is shown to everyone who can open the post, so only a public or unlisted reply is kept. On a
    // followers-only post a reply to its author is kept too, since everyone who can open the post is in that
    // conversation. Direct messages that happen to reply to a post are never shown.
    private static bool Shown(JsonElement obj, JsonElement activity, PostVisibility parentVisibility, string parentAuthor)
    {
        var source = obj.TryGetProperty("to", out _) || obj.TryGetProperty("cc", out _) ? obj : activity;
        var addressed = InboundChecks.Strings(source, "to").Concat(InboundChecks.Strings(source, "cc")).ToList();
        return addressed.Any(InboundChecks.PublicAddresses.Contains)
               || (parentVisibility == PostVisibility.FollowersOnly && addressed.Contains(parentAuthor));
    }

    private async Task EditAsync(string actor, JsonElement activity, CancellationToken cancellationToken)
    {
        if (!activity.TryGetProperty("object", out var obj) || InboundChecks.Text(obj, "id") is not { } id)
        {
            return;
        }

        var comment = await db.Comments.FirstOrDefaultAsync(x => x.Uri == id && x.RemoteActorId == actor, cancellationToken);
        var content = ContentOf(obj);
        if (comment is null || content.Length == 0)
        {
            return;
        }

        comment.Content = content;
        comment.ContentWarning = WarningOf(obj);
        comment.UpdatedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await CustomEmojis.KeepAsync(db, CustomEmojis.DomainOf(actor), CustomEmojis.TagsOf(obj), cancellationToken);
    }

    private async Task RemoveAsync(string actor, JsonElement activity, CancellationToken cancellationToken)
    {
        var target = InboundChecks.IdOf(activity, "object");
        if (target is null)
        {
            return;
        }

        // The account itself is gone: so are all its comments.
        var doomed = target == actor
            ? db.Comments.Where(x => x.RemoteActorId == actor)
            : db.Comments.Where(x => x.Uri == target && x.RemoteActorId == actor);
        db.Comments.RemoveRange(doomed);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string ContentOf(JsonElement obj)
    {
        var html = InboundChecks.Text(obj, "content")
            ?? (obj.TryGetProperty("contentMap", out var map) && map.ValueKind == JsonValueKind.Object
                ? map.EnumerateObject().Select(p => p.Value).FirstOrDefault(v => v.ValueKind == JsonValueKind.String).GetString()
                : null);
        var text = ActivityPubText.FromHtml(html).Trim();
        return text.Length <= PostLimits.RemoteCommentLength ? text : text[..PostLimits.RemoteCommentLength];
    }

    // Mastodon sends a content warning as summary (plain text, though some servers send HTML).
    private static string? WarningOf(JsonElement obj)
    {
        var text = ActivityPubText.FromHtml(InboundChecks.Text(obj, "summary")).Trim();
        return text.Length == 0 ? null : text.Length <= PostLimits.MaxContentWarningLength ? text : text[..PostLimits.MaxContentWarningLength];
    }

    private static string? WebUrl(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && value!.Length <= 2048
            ? uri.ToString()
            : null;

    // Oldest first, without comments from accounts or servers blocked since they arrived.
    private async Task<List<Comment>> LoadVisibleAsync(IQueryable<Comment> query, CancellationToken cancellationToken)
    {
        var comments = await query.AsNoTracking()
            .Include(x => x.LocalUser)
            .OrderBy(x => x.CreatedUtc)
            .Take(MaxListed)
            .ToListAsync(cancellationToken);

        var remote = comments.Where(x => x.RemoteActorId is not null).Select(x => x.RemoteActorId!).Distinct().ToList();
        if (remote.Count == 0)
        {
            return comments;
        }

        var blockedUsers = await db.BlockedUsers.Where(x => remote.Contains(x.RemoteActorId)).Select(x => x.RemoteActorId).ToListAsync(cancellationToken);
        var domains = remote.Select(InboundChecks.DomainOf).OfType<string>().Distinct().ToList();
        List<string> blockedDomains = [];
        foreach (var domain in domains)
        {
            if (await DomainBlocks.IsSuspendedAsync(db, domain, cancellationToken))
            {
                blockedDomains.Add(domain);
            }
        }

        return comments
            .Where(x => x.RemoteActorId is null
                || (!blockedUsers.Contains(x.RemoteActorId) && !blockedDomains.Contains(InboundChecks.DomainOf(x.RemoteActorId) ?? string.Empty)))
            .Where(x => x.LocalUser is not null || x.RemoteActorId is not null)
            .ToList();
    }

    private async Task<IReadOnlyList<CommentView>> ViewsAsync(HttpRequest request, IQueryable<Comment> query, CancellationToken cancellationToken)
    {
        var comments = await LoadVisibleAsync(query, cancellationToken);
        var remoteIds = comments.Where(x => x.LocalUser is null).Select(x => x.RemoteActorId!).Distinct().ToList();
        var actors = await db.RemoteActors.AsNoTracking()
            .Where(x => remoteIds.Contains(x.Uri))
            .ToDictionaryAsync(x => x.Uri, cancellationToken);
        var localDomain = urls.HandleDomain(request);
        await CustomEmojis.AttachAsync(db, [.. comments, .. actors.Values], cancellationToken);

        return comments
            .Select(c => new CommentView(
                c.Id,
                c.LocalUser is { } user ? AccountSummary.Local(user, localDomain) : AccountSummary.RemoteOrUri(c.RemoteActorId!, actors),
                c.LocalUserId,
                c.Content,
                c.Url,
                c.CreatedUtc,
                c.ContentWarning,
                EmojiView.From(c.Emojis, c.LocalUser?.Emojis ?? actors.GetValueOrDefault(c.RemoteActorId ?? string.Empty)?.Emojis)))
            .ToList();
    }

    private async Task<CommentView> LocalViewAsync(HttpRequest request, Comment comment, Guid authorId, CancellationToken cancellationToken)
    {
        var author = await db.LocalUsers.AsNoTracking().FirstAsync(x => x.Id == authorId, cancellationToken);
        await CustomEmojis.AttachAsync(db, [author], cancellationToken);
        return new CommentView(comment.Id, AccountSummary.Local(author, urls.HandleDomain(request)), authorId, comment.Content, null, comment.CreatedUtc, comment.ContentWarning, EmojiView.From(comment.Emojis, author.Emojis));
    }
}
