using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Microsoft.Extensions.Options;
using System.Collections.Generic;

namespace Studiofed.Web.Services;

// Top-level documents go out through ActivityPubJson.Document so they carry a JSON-LD context; absolute
// URLs come from PublicUrls so they use Federation:PublicBaseUrl when it's set.
public sealed class ActivityPubService : IActivityPubService
{
    private const string PublicAudience = ActivityPubJson.PublicAudience;

    private readonly PublicUrls _urls;

    public ActivityPubService(IOptions<FederationOptions>? federationOptions = null)
    {
        _urls = new PublicUrls(federationOptions ?? Microsoft.Extensions.Options.Options.Create(new FederationOptions()));
    }

    public object BuildWebFinger(HttpRequest request, string username)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{username}");
        var handleDomain = _urls.HandleDomain(request);

        return new
        {
            subject = $"acct:{username}@{handleDomain}",
            aliases = new[]
            {
                actorUrl,
                BuildAbsoluteUrl(request, $"/@{username}")
            },
            links = new[]
            {
                new
                {
                    rel = "self",
                    type = "application/activity+json",
                    href = actorUrl
                },
                new
                {
                    rel = "http://webfinger.net/rel/profile-page",
                    type = "text/html",
                    href = BuildAbsoluteUrl(request, $"/@{username}")
                }
            }
        };
    }

    public object BuildActor(HttpRequest request, LocalUser user)
        => ActivityPubJson.Document(BuildActorObject(request, user));

    // The actor without a context, for embedding (an Update of the actor) and for BuildActor to wrap.
    private Dictionary<string, object?> BuildActorObject(HttpRequest request, LocalUser user)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{user.Username}");
        var publicKeyId = $"{actorUrl}#main-key";
        var sharedInboxUrl = BuildAbsoluteUrl(request, "/users/inbox");

        var actor = new Dictionary<string, object?>
        {
            { "id", actorUrl },
            { "type", "Person" },
            { "preferredUsername", user.Username },
            { "name", string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName },
            { "summary", ActivityPubText.ToHtml(user.Summary, mentions: user.SummaryMentions) },
            // The page people open: Mastodon links "view profile" here.
            { "url", BuildAbsoluteUrl(request, $"/@{user.Username}") },
            { "manuallyApprovesFollowers", !user.AutoApproveFollows },
            { "discoverable", true },
            // FEP-6757: the licence this account's new posts carry unless they say otherwise.
            { "preferredLicense", user.DefaultLicense.Info().Uri },
            { "published", user.CreatedUtc },
            { "inbox", BuildAbsoluteUrl(request, $"/users/{user.Username}/inbox") },
            { "outbox", BuildAbsoluteUrl(request, $"/users/{user.Username}/outbox") },
            { "followers", BuildAbsoluteUrl(request, $"/users/{user.Username}/followers") },
            { "following", BuildAbsoluteUrl(request, $"/users/{user.Username}/following") },
            { "endpoints", new { sharedInbox = sharedInboxUrl } },
            { "publicKey", new
                {
                    id = publicKeyId,
                    owner = actorUrl,
                    publicKeyPem = user.PublicKeyPem
                }
            }
        };

        // A suspended account's actor keeps its address and key but shows nothing else, as Mastodon's does.
        if (user.SuspendedUtc is not null)
        {
            actor["name"] = string.Empty;
            actor["summary"] = string.Empty;
            actor["suspended"] = true;
            return actor;
        }

        actor["tag"] = Emojis(request, user).ToArray();
        if (user.AlsoKnownAs.Count > 0)
        {
            actor["alsoKnownAs"] = user.AlsoKnownAs.ToArray();
        }

        if (!string.IsNullOrEmpty(user.MovedToUri))
        {
            actor["movedTo"] = user.MovedToUri;
        }

        // Add optional icon if present
        if (!string.IsNullOrWhiteSpace(user.IconUrl))
        {
            actor["icon"] = new
            {
                type = "Image",
                url = NormalizeUrl(request, MediaUrls.ResolveAvatarUrl(user.Username, user.IconUrl)!)
            };
        }

        // Add optional image if present
        if (!string.IsNullOrWhiteSpace(user.ImageUrl))
        {
            actor["image"] = new
            {
                type = "Image",
                url = NormalizeUrl(request, MediaUrls.ResolveHeaderUrl(user.Username, user.ImageUrl)!)
            };
        }

        return actor;
    }

    public object BuildFollowersCollection(HttpRequest request, string username, IReadOnlyList<string> actorIds)
        => ActivityPubJson.Document(new
        {
            id = BuildAbsoluteUrl(request, $"/users/{username}/followers"),
            type = "OrderedCollection",
            totalItems = actorIds.Count,
            orderedItems = actorIds
        });

    public object BuildFollowingCollection(HttpRequest request, string username, IReadOnlyList<string> actorIds)
        => ActivityPubJson.Document(new
        {
            id = BuildAbsoluteUrl(request, $"/users/{username}/following"),
            type = "OrderedCollection",
            totalItems = actorIds.Count,
            orderedItems = actorIds
        });

    public object BuildFollowActivity(HttpRequest request, LocalUser user, string targetActorUri, string followActivityId)
        => ActivityPubJson.Document(new
        {
            id = followActivityId,
            type = "Follow",
            actor = BuildAbsoluteUrl(request, $"/users/{user.Username}"),
            @object = targetActorUri
        });

    public object BuildCreateActivity(HttpRequest request, ImagePost post)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{post.Owner!.Username}");
        var postUrl = _urls.PostId(request, post);
        var (to, cc) = BuildAddressing($"{actorUrl}/followers", post);

        return ActivityPubJson.Document(new
        {
            id = $"{postUrl}#create",
            type = "Create",
            actor = actorUrl,
            published = post.CreatedUtc,
            to = to,
            cc = cc,
            @object = BuildImageObject(request, post, 0, 0, 0)
        });
    }

    public object BuildUpdateActivity(HttpRequest request, ImagePost post)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{post.Owner!.Username}");
        var postUrl = _urls.PostId(request, post);
        var (to, cc) = BuildAddressing($"{actorUrl}/followers", post);
        var updated = post.UpdatedUtc ?? DateTimeOffset.UtcNow;

        return ActivityPubJson.Document(new
        {
            id = $"{postUrl}#update-{updated.ToUnixTimeMilliseconds()}",
            type = "Update",
            actor = actorUrl,
            published = updated,
            to = to,
            cc = cc,
            @object = BuildImageObject(request, post, 0, 0, 0)
        });
    }

    public object BuildDeleteActivity(HttpRequest request, ImagePost post, PostVisibility addressedAs)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{post.Owner!.Username}");
        var postUrl = _urls.PostId(request, post);
        var (to, cc) = BuildAddressing($"{actorUrl}/followers", addressedAs);

        return ActivityPubJson.Document(new
        {
            id = $"{postUrl}#delete-{Guid.NewGuid():N}",
            type = "Delete",
            actor = actorUrl,
            to = to,
            cc = cc,
            @object = new { id = postUrl, type = "Tombstone" }
        });
    }

    private static (string[] To, string[] Cc) BuildAddressing(string followersUrl, PostVisibility visibility)
        => visibility switch
        {
            PostVisibility.Public => ([PublicAudience], [followersUrl]),
            PostVisibility.Unlisted => ([followersUrl], [PublicAudience]),
            PostVisibility.FollowersOnly => ([followersUrl], []),
            _ => ([], [])
        };

    // The people mentioned are addressed too, as Mastodon does. Those found for a followers-only post all follow its
    // owner (see IMentions), and a private post has none.
    private static (string[] To, string[] Cc) BuildAddressing(string followersUrl, ImagePost post)
    {
        var (to, cc) = BuildAddressing(followersUrl, post.Visibility);
        return (to, [.. cc, .. Mentioned(post).Select(x => x.Uri)]);
    }

    private static IEnumerable<PostMention> Mentioned(ImagePost post) => post.Mentions.Where(x => !x.Former).DistinctBy(x => x.Uri);

    public object BuildUpdateActorActivity(HttpRequest request, LocalUser user)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{user.Username}");
        return ActivityPubJson.Document(new
        {
            id = $"{actorUrl}#update-{Guid.NewGuid():N}",
            type = "Update",
            actor = actorUrl,
            to = new[] { PublicAudience },
            @object = BuildActorObject(request, user)
        });
    }

    public object BuildAcceptFollowActivity(HttpRequest request, LocalUser user, string followerActorId, string followActivityId)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{user.Username}");
        return ActivityPubJson.Document(new
        {
            id = $"{actorUrl}#accept-{Guid.NewGuid():N}",
            type = "Accept",
            actor = actorUrl,
            @object = new
            {
                id = followActivityId,
                type = "Follow",
                actor = followerActorId,
                @object = actorUrl
            }
        });
    }

    public object BuildRejectFollowActivity(HttpRequest request, LocalUser user, string followerActorId, string followActivityId)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{user.Username}");
        return ActivityPubJson.Document(new
        {
            id = $"{actorUrl}#reject-{Guid.NewGuid():N}",
            type = "Reject",
            actor = actorUrl,
            @object = new
            {
                id = followActivityId,
                type = "Follow",
                actor = followerActorId,
                @object = actorUrl
            }
        });
    }

    public object BuildLikeActivity(HttpRequest request, string actorUsername, string objectUri, string likeActivityId)
        => ActivityPubJson.Document(new
        {
            id = likeActivityId,
            type = "Like",
            actor = BuildAbsoluteUrl(request, $"/users/{actorUsername}"),
            @object = objectUri
        });

    public object BuildCommentObject(HttpRequest request, string authorUsername, Comment comment, CommentParent parent)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{authorUsername}");
        var (to, cc) = CommentAddressing(actorUrl, parent, comment);
        return new
        {
            id = comment.Uri,
            type = "Note",
            attributedTo = actorUrl,
            inReplyTo = parent.Uri,
            content = ActivityPubText.ToHtml(comment.Content, mentions: comment.Mentions),
            summary = comment.ContentWarning,
            sensitive = comment.ContentWarning is not null,
            published = comment.CreatedUtc,
            url = parent.PageUrl,
            to,
            cc,
            // A Mention is what makes Mastodon notify someone: the post's author, and anyone the comment names.
            tag = (parent.AuthorUri == actorUrl ? [] : new[] { (Uri: parent.AuthorUri, Handle: parent.AuthorHandle) })
                .Concat(comment.Mentions.Select(x => (x.Uri, x.Handle)))
                .DistinctBy(x => x.Uri)
                .Select(x => (object)new { type = "Mention", href = x.Uri, name = x.Handle })
                .Concat(Emojis(request, comment))
                .ToArray()
        };
    }

    public object BuildCreateCommentActivity(HttpRequest request, string authorUsername, Comment comment, CommentParent parent)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{authorUsername}");
        var (to, cc) = CommentAddressing(actorUrl, parent, comment);
        return ActivityPubJson.Document(new
        {
            id = $"{comment.Uri}#create",
            type = "Create",
            actor = actorUrl,
            published = comment.CreatedUtc,
            to,
            cc,
            @object = BuildCommentObject(request, authorUsername, comment, parent)
        });
    }

    public object BuildDeleteCommentActivity(HttpRequest request, string authorUsername, Comment comment, CommentParent parent)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{authorUsername}");
        var (to, cc) = CommentAddressing(actorUrl, parent, comment);
        return ActivityPubJson.Document(new
        {
            id = $"{comment.Uri}#delete",
            type = "Delete",
            actor = actorUrl,
            to,
            cc,
            @object = new { id = comment.Uri, type = "Tombstone" }
        });
    }

    // Addressed by the comment's own visibility, as Mastodon addresses a reply: always to the post's author and the
    // people it mentions; public in to (public) or cc (unlisted); the commenter's followers unless it's private
    // (Mastodon's "direct", which reaches only those it names).
    private static (string[] To, string[] Cc) CommentAddressing(string actorUrl, CommentParent parent, Comment comment)
    {
        var followers = $"{actorUrl}/followers";
        string[] author = parent.AuthorUri == actorUrl ? [] : [parent.AuthorUri];
        string[] mentioned = [.. comment.Mentions.Select(x => x.Uri).Distinct().Where(x => x != parent.AuthorUri && x != actorUrl)];
        return comment.Visibility switch
        {
            PostVisibility.Public => ([PublicAudience], [followers, .. author, .. mentioned]),
            PostVisibility.Unlisted => ([followers, .. author], [PublicAudience, .. mentioned]),
            PostVisibility.FollowersOnly => ([followers], [.. author, .. mentioned]),
            _ => ([.. author, .. mentioned], [])
        };
    }

    public object BuildAnnounceActivity(HttpRequest request, string actorUsername, string announceActivityId, string objectUri, string authorUri, bool unlisted, DateTimeOffset published)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{actorUsername}");
        var followers = $"{actorUrl}/followers";
        var cc = new List<string>();
        if (unlisted)
        {
            cc.Add(PublicAudience);
        }
        else
        {
            cc.Add(followers);
        }

        if (authorUri != actorUrl)
        {
            cc.Add(authorUri);
        }

        return ActivityPubJson.Document(new
        {
            id = announceActivityId,
            type = "Announce",
            actor = actorUrl,
            published,
            to = new[] { unlisted ? followers : PublicAudience },
            cc,
            @object = objectUri
        });
    }

    public object BuildUndoActivity(HttpRequest request, string actorUsername, object targetObject)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{actorUsername}");
        return ActivityPubJson.Document(new
        {
            id = $"{actorUrl}#undo-{Guid.NewGuid():N}",
            type = "Undo",
            actor = actorUrl,
            @object = targetObject
        });
    }

    public object BuildImageObject(HttpRequest request, ImagePost post, int likesCount, int sharesCount, int repliesCount)
    {
        var actorUrl = BuildAbsoluteUrl(request, $"/users/{post.Owner?.Username}");
        var postUrl = _urls.PostId(request, post);
        // A watermarked image is served as the largest WebP rendition, and its URL changes with the watermark, so a
        // new licence sent in an Update makes other servers fetch the image again.
        var watermark = Watermarks.For(post, post.Owner, _urls.HandleDomain(request));
        var largest = MediaRenditionService.Widths[^1];
        // The Note carries its own audience, as the activities around it do. Mastodon falls back to the activity's,
        // but Iceshrimp (and Misskey forks) read only the Note's, and without one took every post as a direct
        // message to nobody, kept out of every timeline. It also matters when the Note is fetched on its own.
        var (to, cc) = BuildAddressing($"{actorUrl}/followers", post);

        return new
        {
            id = postUrl,
            // A Note, as Pixelfed sends: Mastodon treats an Image object as a "converted" type and shows its name
            // and a link instead of the caption.
            type = "Note",
            attributedTo = actorUrl,
            to,
            cc,
            content = ActivityPubText.PostHtml(post.Caption, post.Tags, tag => BuildAbsoluteUrl(request, $"/explore?tag={Uri.EscapeDataString(tag)}"), post.Mentions),
            // Mastodon and Pixelfed show summary as a content warning over the post, and blur its images when
            // sensitive is true.
            summary = post.ContentWarning,
            sensitive = post.Sensitive,
            // FEP-6757, as Pixelfed sends it.
            license = post.License.Info().Uri,
            published = post.CreatedUtc,
            // Mastodon only applies an Update whose object carries a newer "updated" time.
            updated = post.UpdatedUtc,
            // The page people open from a remote server ("open original" on Mastodon).
            url = BuildAbsoluteUrl(request, $"/photo/{post.Id}"),
            // A Mention is what makes the account's server notify them.
            tag = post.Tags
                .Select(t => new { type = "Hashtag", name = $"#{t}", href = BuildAbsoluteUrl(request, $"/explore?tag={Uri.EscapeDataString(t)}") })
                .Concat(Mentioned(post).Select(m => new { type = "Mention", name = m.Handle, href = m.Uri }))
                .Concat(Emojis(request, post))
                .ToArray(),
            // Every image in order. Servers that show fewer (Mastodon shows four) still link to the full post via url.
            attachment = post.Ordered.Select(m =>
            {
                // A watermarked image is served as its largest rendition, or largest moving one for an animation.
                var cap = m.Animated ? MediaRenditionService.AnimatedWidths[^1] : largest;
                var scale = watermark is not null && m is { Width: > 0, Height: > 0 }
                    ? Math.Min(1, Math.Min((double)cap / m.Width.Value, (double)MediaRenditionService.MaxHeight / m.Height.Value))
                    : 1;
                return new
                {
                    type = "Document",
                    mediaType = watermark is null ? m.ContentType : "image/webp",
                    url = BuildAbsoluteUrl(request, Watermarks.Versioned(MediaUrls.PostMedia(post.Id, m.Id), watermark)),
                    name = m.AltText,
                    width = m.Width is { } w ? (int?)Math.Round(w * scale) : null,
                    height = m.Height is { } h ? (int?)Math.Round(h * scale) : null,
                    blurhash = m.BlurHash
                };
            }).ToArray(),
            likes = BuildAbsoluteUrl(request, $"/posts/{post.Id}/likes"),
            shares = BuildAbsoluteUrl(request, $"/posts/{post.Id}/shares"),
            replies = BuildAbsoluteUrl(request, $"/posts/{post.Id}/replies"),
            likesCount,
            sharesCount,
            repliesCount
        };
    }

    // Other servers show a :shortcode: as the image its Emoji tag gives.
    private IEnumerable<object> Emojis(HttpRequest request, IEmojiText text)
        => text.Emojis.Select(x => CustomEmojis.ToActivityPub(_urls, request, x));

    private string BuildAbsoluteUrl(HttpRequest request, string path) => _urls.Absolute(request, path);

    private string NormalizeUrl(HttpRequest request, string value)
    {
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        return value.StartsWith("/", StringComparison.Ordinal)
            ? BuildAbsoluteUrl(request, value)
            : BuildAbsoluteUrl(request, $"/{value}");
    }
}

