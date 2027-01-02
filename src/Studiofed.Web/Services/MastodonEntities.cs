using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>Someone shown as a Mastodon Account: a user here, a stored remote actor, or just an actor's URI.</summary>
public sealed record AccountRef(LocalUser? Local = null, RemoteActor? Remote = null, string? Uri = null);

/// <summary>Who boosted a post into a list, and the boost's own id and time, which its reblog status takes.</summary>
public sealed record StatusReblog(Guid Id, DateTimeOffset At, string ActivityId, LocalUser? Local = null, RemoteActor? Remote = null);

/// <summary>
/// What a Mastodon Status is made from: a post here, a remote post, or a comment on either (a reply, in Mastodon's
/// terms), and, when it's there because someone boosted it, the boost. Comments load with their post and author.
/// </summary>
public sealed record StatusSource(ImagePost? Post = null, RemotePost? RemotePost = null, Comment? Comment = null, StatusReblog? Reblog = null)
{
    public Guid Id => Post?.Id ?? RemotePost?.Id ?? Comment!.Id;

    public static StatusSource From(TimelineEntry entry) => entry switch
    {
        { LocalBoost: { } b } => new(b.Post, b.RemotePost, Reblog: new StatusReblog(b.Id, b.BoostedUtc, b.ActivityId, Local: b.Booster)),
        { RemoteBoost: { } b } => new(null, b.RemotePost, Reblog: new StatusReblog(b.Id, b.BoostedUtc, b.ActivityId, Remote: b.Booster)),
        _ => new(entry.Post, entry.RemotePost)
    };
}

/// <summary>
/// Studiofed's posts, comments and accounts as the entities of Mastodon's client API (docs.joinmastodon.org/entities),
/// for apps such as Elk. Ids are Studiofed's own: posts, remote posts and comments share one space of ids, and a
/// reblog's id is its boost's. Followers-only and private posts map to Mastodon's private and direct visibilities.
/// Remote accounts' counts aren't known here, so they're zero.
/// </summary>
public sealed class MastodonEntities(AppDbContext db, PublicUrls urls, ILikes likes, ILocalBoosts boosts)
{
    // ---- accounts ----

    /// <summary>The accounts, in the order given.</summary>
    public async Task<List<object>> AccountsAsync(HttpRequest request, IReadOnlyList<AccountRef> refs, CancellationToken cancellationToken = default)
    {
        var accounts = await AccountMapAsync(request, refs, cancellationToken);
        return [.. refs.Select(r => accounts[Key(r)])];
    }

    public async Task<object> AccountAsync(HttpRequest request, AccountRef account, CancellationToken cancellationToken = default)
        => (await AccountsAsync(request, [account], cancellationToken))[0];

    // Each account once, by Key. Uri-only refs are matched to stored actors.
    private async Task<Dictionary<string, object>> AccountMapAsync(HttpRequest request, IEnumerable<AccountRef> refs, CancellationToken cancellationToken)
    {
        var list = refs.ToList();
        var locals = list.Where(r => r.Local is not null).Select(r => r.Local!).DistinctBy(x => x.Id).ToList();
        var uris = list.Where(r => r.Local is null && r.Remote is null && r.Uri is not null).Select(r => r.Uri!).Distinct().ToList();
        var stored = uris.Count == 0
            ? new Dictionary<string, RemoteActor>()
            : await db.RemoteActors.AsNoTracking().Where(a => uris.Contains(a.Uri)).ToDictionaryAsync(a => a.Uri, cancellationToken);
        var remotes = list.Where(r => r.Remote is not null).Select(r => r.Remote!).Concat(stored.Values).DistinctBy(x => x.Uri).ToList();
        await CustomEmojis.AttachAsync(db, [.. locals, .. remotes], cancellationToken);
        var counts = await CountsAsync([.. locals.Select(x => x.Id)], cancellationToken);

        var map = new Dictionary<string, object>();
        foreach (var user in locals)
        {
            map[Key(new AccountRef(user))] = Local(request, user, counts.GetValueOrDefault(user.Id));
        }

        foreach (var actor in remotes)
        {
            map[Key(new AccountRef(Remote: actor))] = Remote(request, actor);
        }

        foreach (var uri in uris)
        {
            map[Key(new AccountRef(Uri: uri))] = stored.TryGetValue(uri, out var actor) ? map[Key(new AccountRef(Remote: actor))] : Unknown(request, uri);
        }

        return map;
    }

    private static string Key(AccountRef r) => r.Local is { } local ? $"l:{local.Id}" : $"r:{r.Remote?.Uri ?? r.Uri}";

    private readonly record struct Counts(int Statuses, int Followers, int Following);

    private async Task<Dictionary<Guid, Counts>> CountsAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
        {
            return [];
        }

        var statuses = await db.ImagePosts.Where(x => userIds.Contains(x.OwnerId)).ListedFor(PostAudience.Anyone)
            .GroupBy(x => x.OwnerId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
        var followers = await db.FollowRequests.Where(x => userIds.Contains(x.LocalUserId) && x.Approved && !x.Rejected)
            .GroupBy(x => x.LocalUserId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
        var followingLocal = await db.FollowRequests.Where(x => x.FollowerUserId != null && userIds.Contains(x.FollowerUserId.Value) && x.Approved && !x.Rejected)
            .GroupBy(x => x.FollowerUserId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
        var followingRemote = await db.RemoteFollows.Where(x => userIds.Contains(x.LocalUserId) && x.State == RemoteFollowState.Accepted)
            .GroupBy(x => x.LocalUserId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
        return userIds.ToDictionary(id => id, id => new Counts(
            statuses.GetValueOrDefault(id),
            followers.GetValueOrDefault(id),
            followingLocal.GetValueOrDefault(id) + followingRemote.GetValueOrDefault(id)));
    }

    private object Local(HttpRequest request, LocalUser user, Counts counts)
    {
        var placeholder = Placeholder(request);
        var avatar = MediaUrls.ResolveAvatarUrl(user.Username, user.IconUrl) is { } avatarUrl ? Absolute(request, avatarUrl) : placeholder;
        var header = MediaUrls.ResolveHeaderUrl(user.Username, user.ImageUrl) is { } headerUrl ? Absolute(request, headerUrl) : placeholder;
        return new
        {
            id = user.Id.ToString(),
            username = user.Username,
            acct = user.Username,
            url = urls.Absolute(request, $"/@{user.Username}"),
            uri = urls.Absolute(request, $"/users/{user.Username}"),
            display_name = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName,
            note = ActivityPubText.ToHtml(user.Summary, mentions: user.SummaryMentions),
            avatar,
            avatar_static = avatar,
            header,
            header_static = header,
            locked = !user.AutoApproveFollows,
            fields = Array.Empty<object>(),
            emojis = Emojis(request, user.Emojis),
            bot = false,
            group = false,
            discoverable = (bool?)null,
            indexable = false,
            hide_collections = false,
            created_at = Time(user.CreatedUtc.UtcDateTime.Date),
            last_status_at = (string?)null,
            statuses_count = counts.Statuses,
            followers_count = counts.Followers,
            following_count = counts.Following,
            roles = Array.Empty<object>()
        };
    }

    private object Remote(HttpRequest request, RemoteActor actor)
    {
        var placeholder = Placeholder(request);
        return new
        {
            id = actor.Id.ToString(),
            username = actor.Username,
            acct = $"{actor.Username}@{actor.Domain}",
            url = actor.ProfileUrl ?? actor.Uri,
            uri = actor.Uri,
            display_name = string.IsNullOrWhiteSpace(actor.DisplayName) ? actor.Username : actor.DisplayName,
            note = ActivityPubText.ToHtml(actor.Summary, mentions: actor.SummaryMentions),
            avatar = actor.AvatarUrl ?? placeholder,
            avatar_static = actor.AvatarUrl ?? placeholder,
            header = actor.HeaderUrl ?? placeholder,
            header_static = actor.HeaderUrl ?? placeholder,
            locked = actor.ManuallyApprovesFollowers,
            fields = Array.Empty<object>(),
            emojis = Emojis(request, actor.Emojis),
            bot = actor.Type is "Service" or "Application",
            group = actor.Type == "Group",
            discoverable = (bool?)null,
            indexable = false,
            hide_collections = true,
            created_at = Time(actor.FetchedUtc.UtcDateTime.Date),
            last_status_at = (string?)null,
            statuses_count = 0,
            followers_count = 0,
            following_count = 0,
            roles = Array.Empty<object>()
        };
    }

    // An actor never stored here, named from their URI, with an id made from it.
    private object Unknown(HttpRequest request, string uri)
    {
        var summary = AccountSummary.FromUri(uri);
        var placeholder = Placeholder(request);
        return new
        {
            id = IdFor(uri).ToString(),
            username = summary.Username,
            acct = summary.Handle.TrimStart('@'),
            url = uri,
            uri,
            display_name = summary.DisplayName,
            note = string.Empty,
            avatar = placeholder,
            avatar_static = placeholder,
            header = placeholder,
            header_static = placeholder,
            locked = false,
            fields = Array.Empty<object>(),
            emojis = Array.Empty<object>(),
            bot = false,
            group = false,
            discoverable = (bool?)null,
            indexable = false,
            hide_collections = true,
            created_at = Time(DateTime.UnixEpoch),
            last_status_at = (string?)null,
            statuses_count = 0,
            followers_count = 0,
            following_count = 0,
            roles = Array.Empty<object>()
        };
    }

    /// <summary>A stable id for an account known only by its URI.</summary>
    public static Guid IdFor(string uri) => new(SHA256.HashData(Encoding.UTF8.GetBytes(uri)).AsSpan(0, 16));

    // ---- statuses ----

    /// <summary>The statuses, in the order given, as <paramref name="viewerId"/> sees them.</summary>
    public async Task<List<object>> StatusesAsync(HttpRequest request, IReadOnlyList<StatusSource> sources, Guid? viewerId, CancellationToken cancellationToken = default)
    {
        if (sources.Count == 0)
        {
            return [];
        }

        var localIds = sources.Where(s => s.Post is not null).Select(s => s.Post!.Id).Distinct().ToList();
        var remoteIds = sources.Where(s => s.RemotePost is not null).Select(s => s.RemotePost!.Id).Distinct().ToList();
        var context = new StatusContext(
            request,
            Watermarks.HandleDomain(request),
            await likes.ForPostsAsync(localIds, viewerId, cancellationToken),
            await likes.ForRemotePostsAsync(remoteIds, viewerId, cancellationToken),
            await boosts.ForPostsAsync(localIds, viewerId, cancellationToken),
            await boosts.ForRemotePostsAsync(remoteIds, viewerId, cancellationToken),
            await db.Comments.Where(c => c.PostId != null && localIds.Contains(c.PostId.Value)).ReadableBy(db, null).GroupBy(c => c.PostId!.Value)
                .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken),
            await db.Comments.Where(c => c.RemotePostId != null && remoteIds.Contains(c.RemotePostId.Value)).ReadableBy(db, null).GroupBy(c => c.RemotePostId!.Value)
                .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken),
            [],
            []);

        await CustomEmojis.AttachAsync(db, [.. sources.Select(s => s.Post), .. sources.Select(s => s.RemotePost), .. sources.Select(s => s.Comment)], cancellationToken);
        var accounts = sources.SelectMany(AuthorsOf).ToList();
        foreach (var (key, account) in await AccountMapAsync(request, accounts, cancellationToken))
        {
            context.Accounts[key] = account;
        }

        var mentioned = sources.SelectMany(s => s.Post?.Mentions ?? s.RemotePost?.Mentions ?? s.Comment?.Mentions ?? []).Select(m => m.Uri).Distinct().ToList();
        foreach (var (uri, id) in await MentionIdsAsync(request, mentioned, cancellationToken))
        {
            context.MentionIds[uri] = id;
        }

        return [.. sources.Select(s => Status(s, context))];
    }

    public async Task<object> StatusAsync(HttpRequest request, StatusSource source, Guid? viewerId, CancellationToken cancellationToken = default)
        => (await StatusesAsync(request, [source], viewerId, cancellationToken))[0];

    private sealed record StatusContext(
        HttpRequest Request,
        string HandleDomain,
        IReadOnlyDictionary<Guid, LikeStats> Likes,
        IReadOnlyDictionary<Guid, LikeStats> RemoteLikes,
        IReadOnlyDictionary<Guid, BoostStats> Boosts,
        IReadOnlyDictionary<Guid, BoostStats> RemoteBoosts,
        Dictionary<Guid, int> Replies,
        Dictionary<Guid, int> RemoteReplies,
        Dictionary<string, object> Accounts,
        Dictionary<string, string> MentionIds);

    private static IEnumerable<AccountRef> AuthorsOf(StatusSource source)
    {
        if (source.Post?.Owner is { } owner)
        {
            yield return new AccountRef(owner);
        }

        if (source.RemotePost?.RemoteActor is { } actor)
        {
            yield return new AccountRef(Remote: actor);
        }

        if (source.Comment is { } comment)
        {
            yield return CommentAuthor(comment);
        }

        if (source.Reblog is { } reblog)
        {
            yield return new AccountRef(reblog.Local, reblog.Remote);
        }
    }

    private static AccountRef CommentAuthor(Comment comment) => comment.LocalUser is { } user ? new AccountRef(user) : new AccountRef(Uri: comment.RemoteActorId);

    private object Status(StatusSource source, StatusContext context)
    {
        var status = source.Post is { } post ? PostStatus(post, context)
            : source.RemotePost is { } remote ? RemoteStatus(remote, context)
            : CommentStatus(source.Comment!, context);
        if (source.Reblog is not { } reblog)
        {
            return status;
        }

        var reblogged = source.Post is { } boosted
            ? context.Boosts.GetValueOrDefault(boosted.Id).BoostedByMe
            : source.RemotePost is { } remoteBoosted && context.RemoteBoosts.GetValueOrDefault(remoteBoosted.Id).BoostedByMe;
        return ReblogStatus(reblog, status, reblogged, context);
    }

    private object PostStatus(ImagePost post, StatusContext context)
    {
        var request = context.Request;
        var likeStats = context.Likes.GetValueOrDefault(post.Id);
        var boostStats = context.Boosts.GetValueOrDefault(post.Id);
        var watermark = Watermarks.For(post, post.Owner, context.HandleDomain);
        return StatusObject(
            id: post.Id,
            createdUtc: post.CreatedUtc,
            inReplyTo: null,
            sensitive: post.Sensitive,
            spoiler: post.ContentWarning,
            visibility: post.Visibility switch
            {
                PostVisibility.Public => "public",
                PostVisibility.Unlisted => "unlisted",
                PostVisibility.FollowersOnly => "private",
                _ => "direct"
            },
            uri: urls.PostId(request, post),
            url: urls.Absolute(request, $"/photo/{post.Id}"),
            replies: context.Replies.GetValueOrDefault(post.Id),
            reblogs: boostStats.Count,
            favourites: likeStats.Count,
            editedUtc: post.UpdatedUtc,
            favourited: likeStats.LikedByMe,
            reblogged: boostStats.BoostedByMe,
            content: ActivityPubText.PostHtml(post.Caption, post.Tags, tag => TagUrl(request, tag), post.Mentions),
            account: context.Accounts[Key(new AccountRef(post.Owner))],
            media: post.Ordered.Select(m =>
            {
                var url = urls.Absolute(request, Watermarks.Versioned(MediaUrls.PostMedia(post.Id, m.Id), watermark));
                return Attachment(m.Id, "image", url, $"{url}{(url.Contains('?') ? '&' : '?')}w=480", null, m.Width, m.Height, m.AltText, m.BlurHash);
            }),
            mentions: Mentions(post.Mentions, context),
            tags: post.Tags.Select(t => Tag(request, t)),
            emojis: Emojis(request, post.Emojis));
    }

    private object RemoteStatus(RemotePost post, StatusContext context)
    {
        var request = context.Request;
        var likeStats = context.RemoteLikes.GetValueOrDefault(post.Id);
        var boostStats = context.RemoteBoosts.GetValueOrDefault(post.Id);
        return StatusObject(
            id: post.Id,
            createdUtc: post.PublishedUtc,
            inReplyTo: null,
            sensitive: post.Sensitive,
            spoiler: post.ContentWarning,
            visibility: post.Visibility switch
            {
                RemotePostVisibility.Public => "public",
                RemotePostVisibility.Unlisted => "unlisted",
                _ => "private"
            },
            uri: post.Uri,
            url: post.Url ?? post.Uri,
            replies: context.RemoteReplies.GetValueOrDefault(post.Id),
            reblogs: boostStats.Count,
            favourites: likeStats.Count,
            editedUtc: post.UpdatedUtc,
            favourited: likeStats.LikedByMe,
            reblogged: boostStats.BoostedByMe,
            content: ActivityPubText.PostHtml(post.Content, post.Tags, tag => TagUrl(request, tag), post.Mentions),
            account: context.Accounts[Key(new AccountRef(Remote: post.RemoteActor))],
            // A server blocked with reject media has its images left out.
            media: post.MediaHidden ? [] : post.Ordered.Select(m =>
            {
                var type = m.Kind switch
                {
                    RemoteMediaKind.Image => "image",
                    RemoteMediaKind.Gif => "gifv",
                    RemoteMediaKind.Video => "video",
                    RemoteMediaKind.Audio => "audio",
                    _ => "unknown"
                };
                return Attachment(m.Id, type, m.Url, m.Kind == RemoteMediaKind.Image ? m.Url : null, m.Url, m.Width, m.Height, m.AltText, m.BlurHash);
            }),
            mentions: Mentions(post.Mentions, context),
            tags: post.Tags.Select(t => Tag(request, t)),
            emojis: Emojis(request, post.Emojis));
    }

    // A comment is a reply to its post, with its own visibility. Comments can't be liked or boosted.
    private object CommentStatus(Comment comment, StatusContext context)
    {
        var request = context.Request;
        var parentAccountId = comment.Post?.OwnerId.ToString() ?? comment.RemotePost?.RemoteActorId.ToString();
        return StatusObject(
            id: comment.Id,
            createdUtc: comment.CreatedUtc,
            inReplyTo: ((comment.PostId ?? comment.RemotePostId)?.ToString(), parentAccountId),
            sensitive: comment.ContentWarning is not null,
            spoiler: comment.ContentWarning,
            visibility: comment.Visibility switch
            {
                PostVisibility.Public => "public",
                PostVisibility.Unlisted => "unlisted",
                PostVisibility.FollowersOnly => "private",
                _ => "direct"
            },
            uri: comment.Uri,
            url: comment.Url ?? (comment.PostId is { } postId ? urls.Absolute(request, $"/photo/{postId}") : comment.Uri),
            replies: 0,
            reblogs: 0,
            favourites: 0,
            editedUtc: comment.UpdatedUtc,
            favourited: false,
            reblogged: false,
            content: ActivityPubText.ToHtml(comment.Content, tag => TagUrl(request, tag), comment.Mentions),
            account: context.Accounts[Key(CommentAuthor(comment))],
            media: [],
            mentions: Mentions(comment.Mentions, context),
            tags: PostTags.InText(comment.Content).Select(PostTags.Clean).Distinct().Select(t => Tag(request, t)),
            emojis: Emojis(request, comment.Emojis));
    }

    private static object ReblogStatus(StatusReblog reblog, object status, bool reblogged, StatusContext context)
    {
        return new
        {
            id = reblog.Id.ToString(),
            created_at = Time(reblog.At),
            in_reply_to_id = (string?)null,
            in_reply_to_account_id = (string?)null,
            sensitive = false,
            spoiler_text = string.Empty,
            visibility = "public",
            language = (string?)null,
            uri = reblog.ActivityId,
            url = (string?)null,
            replies_count = 0,
            reblogs_count = 0,
            favourites_count = 0,
            edited_at = (string?)null,
            favourited = false,
            reblogged,
            muted = false,
            bookmarked = false,
            pinned = false,
            content = string.Empty,
            filtered = Array.Empty<object>(),
            reblog = status,
            application = (object?)null,
            account = context.Accounts[Key(new AccountRef(reblog.Local, reblog.Remote))],
            media_attachments = Array.Empty<object>(),
            mentions = Array.Empty<object>(),
            tags = Array.Empty<object>(),
            emojis = Array.Empty<object>(),
            card = (object?)null,
            poll = (object?)null
        };
    }

    private static object StatusObject(
        Guid id,
        DateTimeOffset createdUtc,
        (string? Id, string? AccountId)? inReplyTo,
        bool sensitive,
        string? spoiler,
        string visibility,
        string uri,
        string url,
        int replies,
        int reblogs,
        int favourites,
        DateTimeOffset? editedUtc,
        bool favourited,
        bool reblogged,
        string content,
        object account,
        IEnumerable<object> media,
        IEnumerable<object> mentions,
        IEnumerable<object> tags,
        IEnumerable<object> emojis) => new
        {
            id = id.ToString(),
            created_at = Time(createdUtc),
            in_reply_to_id = inReplyTo?.Id,
            in_reply_to_account_id = inReplyTo?.AccountId,
            sensitive,
            spoiler_text = spoiler ?? string.Empty,
            visibility,
            language = (string?)null,
            uri,
            url,
            replies_count = replies,
            reblogs_count = reblogs,
            favourites_count = favourites,
            edited_at = editedUtc is { } edited ? Time(edited) : null,
            favourited,
            reblogged,
            muted = false,
            bookmarked = false,
            pinned = false,
            content,
            filtered = Array.Empty<object>(),
            reblog = (object?)null,
            application = (object?)null,
            account,
            media_attachments = media.ToList(),
            mentions = mentions.ToList(),
            tags = tags.ToList(),
            emojis = emojis.ToList(),
            card = (object?)null,
            poll = (object?)null
        };

    private static object Attachment(Guid id, string type, string url, string? previewUrl, string? remoteUrl, int? width, int? height, string? description, string? blurHash) => new
    {
        id = id.ToString(),
        type,
        url,
        preview_url = previewUrl,
        remote_url = remoteUrl,
        meta = width is > 0 && height is > 0
            ? new { original = new { width, height, size = $"{width}x{height}", aspect = (double)width.Value / height.Value } }
            : null,
        description,
        blurhash = blurHash
    };

    private static IEnumerable<object> Mentions(IEnumerable<PostMention> mentions, StatusContext context)
        => mentions.Where(m => !m.Former).Select(m =>
        {
            var handle = m.Handle.TrimStart('@');
            var at = handle.IndexOf('@');
            var username = at < 0 ? handle : handle[..at];
            var local = at < 0 || string.Equals(handle[(at + 1)..], context.HandleDomain, StringComparison.OrdinalIgnoreCase);
            return (object)new { id = context.MentionIds.GetValueOrDefault(m.Uri) ?? IdFor(m.Uri).ToString(), username, acct = local ? username : handle, url = m.Url };
        });

    // Mentioned accounts' ids: stored actors' and local users' (by their actor URI here); the rest made from the URI.
    private async Task<Dictionary<string, string>> MentionIdsAsync(HttpRequest request, IReadOnlyCollection<string> uris, CancellationToken cancellationToken)
    {
        if (uris.Count == 0)
        {
            return [];
        }

        var ids = await db.RemoteActors.AsNoTracking().Where(a => uris.Contains(a.Uri)).ToDictionaryAsync(a => a.Uri, a => a.Id.ToString(), cancellationToken);
        var prefix = urls.Absolute(request, "/users/");
        var names = uris.Where(u => u.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(u => u[prefix.Length..].ToLowerInvariant(), u => u);
        if (names.Count > 0)
        {
            var keys = names.Keys.ToList();
            foreach (var user in await db.LocalUsers.AsNoTracking().Where(x => keys.Contains(x.Username.ToLower())).Select(x => new { x.Id, x.Username }).ToListAsync(cancellationToken))
            {
                ids[names[user.Username.ToLowerInvariant()]] = user.Id.ToString();
            }
        }

        return ids;
    }

    // ---- relationships ----

    /// <summary>How the viewer and each account relate, as Mastodon's Relationship entity, in the order given.</summary>
    public async Task<List<object>> RelationshipsAsync(Guid viewerId, IReadOnlyList<(string Id, LocalUser? Local, RemoteActor? Remote)> targets, CancellationToken cancellationToken = default)
    {
        var localIds = targets.Where(t => t.Local is not null).Select(t => t.Local!.Id).ToList();
        var remoteIds = targets.Where(t => t.Remote is not null).Select(t => t.Remote!.Id).ToList();
        var remoteUris = targets.Where(t => t.Remote is not null).Select(t => t.Remote!.Uri).ToList();

        var outgoingLocal = await db.FollowRequests.AsNoTracking()
            .Where(x => x.FollowerUserId == viewerId && localIds.Contains(x.LocalUserId) && !x.Rejected)
            .Select(x => new { x.LocalUserId, x.Approved }).ToListAsync(cancellationToken);
        var outgoingRemote = await db.RemoteFollows.AsNoTracking()
            .Where(x => x.LocalUserId == viewerId && remoteIds.Contains(x.RemoteActorId))
            .Select(x => new { x.RemoteActorId, x.State }).ToListAsync(cancellationToken);
        var incoming = await db.FollowRequests.AsNoTracking()
            .Where(x => x.LocalUserId == viewerId && !x.Rejected && ((x.FollowerUserId != null && localIds.Contains(x.FollowerUserId.Value)) || remoteUris.Contains(x.RemoteActorId)))
            .Select(x => new { x.FollowerUserId, x.RemoteActorId, x.Approved }).ToListAsync(cancellationToken);

        return [.. targets.Select(t =>
        {
            bool following, requested, followedBy, requestedBy;
            if (t.Local is { } local)
            {
                var mine = outgoingLocal.FirstOrDefault(x => x.LocalUserId == local.Id);
                var theirs = incoming.FirstOrDefault(x => x.FollowerUserId == local.Id);
                (following, requested) = (mine?.Approved == true, mine is { Approved: false });
                (followedBy, requestedBy) = (theirs?.Approved == true, theirs is { Approved: false });
            }
            else if (t.Remote is { } remote)
            {
                var state = outgoingRemote.FirstOrDefault(x => x.RemoteActorId == remote.Id)?.State;
                var theirs = incoming.FirstOrDefault(x => x.FollowerUserId == null && x.RemoteActorId == remote.Uri);
                (following, requested) = (state == RemoteFollowState.Accepted, state == RemoteFollowState.Pending);
                (followedBy, requestedBy) = (theirs?.Approved == true, theirs is { Approved: false });
            }
            else
            {
                (following, requested, followedBy, requestedBy) = (false, false, false, false);
            }

            return (object)new
            {
                id = t.Id,
                following,
                showing_reblogs = following,
                notifying = false,
                languages = (string[]?)null,
                followed_by = followedBy,
                blocking = false,
                blocked_by = false,
                muting = false,
                muting_notifications = false,
                requested,
                requested_by = requestedBy,
                domain_blocking = false,
                endorsed = false,
                note = string.Empty
            };
        })];
    }

    // ---- small entities ----

    public object Tag(HttpRequest request, string tag) => new { name = tag, url = TagUrl(request, tag), history = Array.Empty<object>(), following = false };

    private string TagUrl(HttpRequest request, string tag) => urls.Absolute(request, $"/explore?tag={Uri.EscapeDataString(tag)}");

    private IEnumerable<object> Emojis(HttpRequest request, IEnumerable<CustomEmoji> emojis)
        => emojis.Where(x => x.Url is not null && x.StaticUrl is not null).Select(x => (object)CustomEmojis.ToMastodon(urls, request, x)).ToList();

    private string Placeholder(HttpRequest request) => urls.Absolute(request, MastodonInstance.DefaultIconPath);

    private string Absolute(HttpRequest request, string url)
        => MediaUrls.IsExternal(url) ? url : urls.Absolute(request, url.StartsWith('/') ? url : $"/{url}");

    /// <summary>A time as Mastodon writes it: UTC, to the millisecond.</summary>
    public static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
