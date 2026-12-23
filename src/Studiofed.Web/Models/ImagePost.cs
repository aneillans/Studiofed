namespace Studiofed.Web.Models;

public enum PostVisibility
{
    Public,
    Unlisted,
    FollowersOnly,
    Private
}

public static class PostVisibilityParser
{
    /// <summary>Parses a client-supplied visibility. Empty means <see cref="PostVisibility.Public"/>.</summary>
    public static bool TryParse(string? value, out PostVisibility visibility)
    {
        visibility = PostVisibility.Public;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "public": visibility = PostVisibility.Public; return true;
            case "unlisted": visibility = PostVisibility.Unlisted; return true;
            case "followers":
            case "followersonly": visibility = PostVisibility.FollowersOnly; return true;
            case "private": visibility = PostVisibility.Private; return true;
            default: return false;
        }
    }

    /// <summary>Public and unlisted posts can be read by anyone with the link; the rest only by the owner.</summary>
    public static bool IsLinkReadable(this PostVisibility visibility)
        => visibility is PostVisibility.Public or PostVisibility.Unlisted;

    /// <summary>Whether someone in <paramref name="audience"/> can open a post by its link.</summary>
    public static bool CanOpen(this PostVisibility visibility, PostAudience audience) => audience switch
    {
        PostAudience.Owner => true,
        PostAudience.Follower => visibility != PostVisibility.Private,
        _ => visibility.IsLinkReadable()
    };

    /// <summary>
    /// The posts someone in <paramref name="audience"/> sees listed on a profile (and steps through on the
    /// photo page). Unlisted posts stay off listings for everyone but their owner.
    /// </summary>
    public static IQueryable<ImagePost> ListedFor(this IQueryable<ImagePost> posts, PostAudience audience) => audience switch
    {
        PostAudience.Owner => posts,
        PostAudience.Follower => posts.Where(x => x.Visibility == PostVisibility.Public || x.Visibility == PostVisibility.FollowersOnly),
        _ => posts.Where(x => x.Visibility == PostVisibility.Public)
    };
}

/// <summary>Who's looking at someone's posts, which decides the visibilities they can see.</summary>
public enum PostAudience
{
    Anyone,

    /// <summary>An approved follower on this server.</summary>
    Follower,
    Owner
}

public sealed class ImagePost : IEmojiText
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OwnerId { get; set; }
    public LocalUser? Owner { get; set; }
    public string Caption { get; set; } = string.Empty;

    /// <summary>The post's images. Keep them in <see cref="PostMedia.Position"/> order; <see cref="Ordered"/> sorts them.</summary>
    public List<PostMedia> Media { get; set; } = [];
    public List<string> Tags { get; set; } = [];

    /// <summary>The accounts the caption mentions, for the federated Note and its deliveries. Empty for private posts.</summary>
    public List<PostMention> Mentions { get; set; } = [];
    public PostVisibility Visibility { get; set; } = PostVisibility.Public;

    /// <summary>The images are hidden until a viewer chooses to see them. Always true when there's a <see cref="ContentWarning"/>.</summary>
    public bool Sensitive { get; set; }

    /// <summary>Text shown in place of the post (its caption and images) until a viewer chooses to see it; null for none.</summary>
    public string? ContentWarning { get; set; }

    /// <summary>The licence the owner gives the photos. Federated as the Note's license (FEP-6757) and shown in the watermark.</summary>
    public PhotoLicense License { get; set; } = PhotoLicense.AllRightsReserved;

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When the owner last edited the caption, alt text, tags, visibility or content warning; null if never.</summary>
    public DateTimeOffset? UpdatedUtc { get; set; }

    /// <summary>
    /// For a post imported from Pixelfed, its ActivityPub id there (https://domain/p/{username}/{id}). It stays the
    /// post's id so other servers still match likes, replies, edits and deletes to the copy they hold; null for
    /// posts made here, whose id is /posts/{Id}.
    /// </summary>
    public string? LegacyUri { get; set; }

    /// <summary>
    /// For a post copied from a Pixelfed server that keeps running (import-pixelfed --posts-only), the post's
    /// address there (https://pixelfed.example/p/{username}/{id}), so running the copy again skips it. The copy is a
    /// post of this server, with its own id; null for every other post.
    /// </summary>
    public string? ImportedFrom { get; set; }

    /// <summary>The images in display order.</summary>
    public IReadOnlyList<PostMedia> Ordered => [.. Media.OrderBy(x => x.Position)];

    /// <summary>The first image: what grids show and what /api/media/{postId} serves.</summary>
    public PostMedia? Cover => Media.MinBy(x => x.Position);

    /// <summary>
    /// Sets the sensitive flag and content warning together. As on Mastodon, a content warning makes the post
    /// sensitive whatever <paramref name="sensitive"/> says; blank text means none.
    /// </summary>
    public void SetSensitivity(bool sensitive, string? contentWarning)
    {
        ContentWarning = string.IsNullOrWhiteSpace(contentWarning) ? null : contentWarning.Trim();
        Sensitive = sensitive || ContentWarning is not null;
    }

    // Custom emoji in the text: see Services.CustomEmojis.AttachAsync.
    string IEmojiText.EmojiDomain => string.Empty;
    IEnumerable<string?> IEmojiText.EmojiTexts => [Caption, ContentWarning];

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public IReadOnlyList<CustomEmoji> Emojis { get; set; } = [];
}

