namespace Studiofed.Web.Models;

/// <summary>Who a remote post was addressed to. Direct messages aren't stored.</summary>
public enum RemotePostVisibility
{
    Public,
    Unlisted,
    FollowersOnly
}

/// <summary>
/// A post from an account on another server, kept while at least one local user has an accepted follow of its
/// author, a followed account boosted it, or a relay brought it (<see cref="RelayedUtc"/>). Its images stay on the
/// author's server and are linked, never copied.
/// </summary>
public sealed class RemotePost : IEmojiText
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The object's ActivityPub id.</summary>
    public string Uri { get; set; } = string.Empty;
    public Guid RemoteActorId { get; set; }
    public RemoteActor? RemoteActor { get; set; }

    /// <summary>
    /// Not stored: set when the author's server is blocked with reject media, so its images are left out of responses
    /// (see <see cref="Services.DomainBlocks.HideRejectedMediaAsync"/>).
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool MediaHidden { get; set; }

    /// <summary>The post's page on its own server, when it gives one.</summary>
    public string? Url { get; set; }

    /// <summary>The post's text, as plain text.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>A content warning (the object's summary), as plain text.</summary>
    public string? ContentWarning { get; set; }
    public bool Sensitive { get; set; }

    /// <summary>The licence the author gave it (the Note's FEP-6757 license), when it's one Studiofed knows.</summary>
    public PhotoLicense? License { get; set; }
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// The people its Note's tags mention, so the handles in <see cref="Content"/> can be linked (see
    /// <see cref="Services.RemoteMentions"/>).
    /// </summary>
    public List<PostMention> Mentions { get; set; } = [];

    public RemotePostVisibility Visibility { get; set; }

    /// <summary>When the author's server says it was published, but never later than when it arrived.</summary>
    public DateTimeOffset PublishedUtc { get; set; }
    public DateTimeOffset? UpdatedUtc { get; set; }

    /// <summary>
    /// The author's own time for the last edit applied (its "updated"), so an older one arriving late is ignored. Null
    /// when it gave none. <see cref="UpdatedUtc"/> is when the edit arrived.
    /// </summary>
    public DateTimeOffset? OriginUpdatedUtc { get; set; }
    public DateTimeOffset ReceivedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// When a relay brought it. A relayed post is kept for the federated timeline whether or not anyone here follows
    /// its author, until Federation:RelayedPostRetentionDays passes (if set).
    /// </summary>
    public DateTimeOffset? RelayedUtc { get; set; }
    public List<RemotePostMedia> Media { get; set; } = [];

    /// <summary>
    /// Its attachments as they were given, while some of them couldn't be checked for being GIFs. They're checked again at
    /// <see cref="MediaCheckUtc"/>. A post with nothing else to show isn't shown until that's known.
    /// </summary>
    public List<PendingAttachment>? PendingMedia { get; set; }
    public DateTimeOffset? MediaCheckUtc { get; set; }
    public int MediaChecks { get; set; }

    public IReadOnlyList<RemotePostMedia> Ordered => [.. Media.OrderBy(x => x.Position)];

    /// <summary>The first image, shown in grids and the feed.</summary>
    public RemotePostMedia? Cover => Media.Where(x => x.Kind.IsShown()).MinBy(x => x.Position);

    // Custom emoji in the text: see Services.CustomEmojis.AttachAsync.
    string IEmojiText.EmojiDomain => RemoteActor?.Domain ?? Services.CustomEmojis.DomainOf(Uri);
    IEnumerable<string?> IEmojiText.EmojiTexts => [Content, ContentWarning];

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public IReadOnlyList<CustomEmoji> Emojis { get; set; } = [];

    /// <summary>Not stored: the emoji its object came with, set when it's parsed (see <see cref="Services.CustomEmojis.KeepAsync"/>).</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public List<EmojiTag> EmojiTags { get; set; } = [];
}

public enum RemoteMediaKind
{
    Image,
    Video,
    Audio,
    Other,

    /// <summary>A silent MP4, which is how Mastodon sends a GIF. Shown as an animated image.</summary>
    Gif
}

public static class RemoteMediaKinds
{
    /// <summary>Whether Studiofed shows this kind of attachment itself: images, and GIFs sent as video.</summary>
    public static bool IsShown(this RemoteMediaKind kind) => kind is RemoteMediaKind.Image or RemoteMediaKind.Gif;
}

/// <summary>
/// An attachment as its post gave it. See <see cref="RemotePost.PendingMedia"/>. <paramref name="Checked"/> is false for one
/// that may still turn out to be a GIF.
/// </summary>
public sealed record PendingAttachment(string Url, string? MediaType, RemoteMediaKind Kind, int? Width, int? Height, string? BlurHash, string? AltText, bool Checked);

/// <summary>One attachment of a remote post, linked at its remote address.</summary>
public sealed class RemotePostMedia
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RemotePostId { get; set; }
    public int Position { get; set; }
    public string Url { get; set; } = string.Empty;
    public string? MediaType { get; set; }
    public RemoteMediaKind Kind { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? BlurHash { get; set; }
    public string? AltText { get; set; }
}
