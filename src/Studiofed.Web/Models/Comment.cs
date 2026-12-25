namespace Studiofed.Web.Models;

/// <summary>
/// A comment: a reply to a local post (<see cref="PostId"/>) or to a post kept from another server
/// (<see cref="RemotePostId"/>), written by a local user (<see cref="LocalUserId"/>) or a remote actor
/// (<see cref="RemoteActorId"/>). Exactly one of each pair is set. Federated as a Note with inReplyTo.
/// Like a Mastodon reply it has its own <see cref="Visibility"/>; see <see cref="Services.CommentAudience"/> for who
/// can read it.
/// </summary>
public sealed class Comment : IEmojiText
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid? PostId { get; set; }
    public ImagePost? Post { get; set; }
    public Guid? RemotePostId { get; set; }
    public RemotePost? RemotePost { get; set; }

    public Guid? LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }

    /// <summary>The remote author's actor URI; null for a local user's comment.</summary>
    public string? RemoteActorId { get; set; }

    /// <summary>The Note's ActivityPub id: ours (/users/{name}/comments/{id}) or the remote author's.</summary>
    public string Uri { get; set; } = string.Empty;

    /// <summary>A remote comment's page on its own server, when it gives one.</summary>
    public string? Url { get; set; }

    /// <summary>The text, as plain text.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>
    /// The accounts a local user's comment mentions, for its Note and its deliveries: on a comment that isn't public,
    /// they're who it's addressed to. Empty for remote comments.
    /// </summary>
    public List<PostMention> Mentions { get; set; } = [];

    /// <summary>
    /// Who can read it, as on Mastodon: anyone who can open the post (public, unlisted); also the author's followers
    /// (followers-only, Mastodon's "private"); or only the people it's addressed to (private, Mastodon's "direct").
    /// The post's author and the comment's are always among its readers.
    /// </summary>
    public PostVisibility Visibility { get; set; } = PostVisibility.Public;

    /// <summary>
    /// The local people it's addressed to besides the post's author: those it mentions, or, for a remote comment, those
    /// its to and cc name. They can read it whatever its <see cref="Visibility"/>.
    /// </summary>
    public List<Guid> AddressedUserIds { get; set; } = [];

    /// <summary>Text shown in place of the comment until a viewer chooses to read it; null for none.</summary>
    public string? ContentWarning { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? UpdatedUtc { get; set; }

    /// <summary>
    /// A remote author's own time for the last edit applied (its "updated"), so an older one arriving late is ignored. Null
    /// when it gave none. <see cref="UpdatedUtc"/> is when the edit arrived.
    /// </summary>
    public DateTimeOffset? OriginUpdatedUtc { get; set; }

    // Custom emoji in the text: see Services.CustomEmojis.AttachAsync.
    string IEmojiText.EmojiDomain => Services.CustomEmojis.DomainOf(RemoteActorId);
    IEnumerable<string?> IEmojiText.EmojiTexts => [Content, ContentWarning];

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public IReadOnlyList<CustomEmoji> Emojis { get; set; } = [];
}
