namespace Studiofed.Web.Models;

/// <summary>
/// A person (or service) on another server, as their ActivityPub actor document describes them. Fetched
/// when someone here looks them up or follows them, and when one of their signed requests arrives.
/// </summary>
public sealed class RemoteActor : IEmojiText
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The actor's id, such as https://mastodon.example/users/bob.</summary>
    public string Uri { get; set; } = string.Empty;
    public string Type { get; set; } = "Person";
    public string Username { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>The bio as plain text (remote bios are HTML).</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>
    /// The people the actor's tags mention, so the handles in <see cref="Summary"/> can be linked (see
    /// <see cref="Services.RemoteMentions"/>).
    /// </summary>
    public List<PostMention> SummaryMentions { get; set; } = [];

    public string? AvatarUrl { get; set; }

    /// <summary>The wide picture across the top of their profile: the actor's <c>image</c>, as Mastodon names it.</summary>
    public string? HeaderUrl { get; set; }

    /// <summary>The page people open, such as https://mastodon.example/@bob.</summary>
    public string? ProfileUrl { get; set; }
    public string Inbox { get; set; } = string.Empty;
    public string? SharedInbox { get; set; }
    public string? FollowersUrl { get; set; }

    /// <summary>The actor's outbox, read once after the first follow to fetch their recent posts.</summary>
    public string? OutboxUrl { get; set; }

    /// <summary>
    /// When their outbox was last read for posts from before anyone here followed them. Null until then, and again
    /// once nobody here follows them.
    /// </summary>
    public DateTimeOffset? OutboxFetchedUtc { get; set; }
    public string? PublicKeyId { get; set; }
    public string? PublicKeyPem { get; set; }
    public bool ManuallyApprovesFollowers { get; set; }

    /// <summary>The actor's <c>alsoKnownAs</c>: its other accounts, which a <c>Move</c> to it must come from.</summary>
    public List<string> AlsoKnownAs { get; set; } = [];

    /// <summary>The actor's <c>movedTo</c>, set by their server or by a <c>Move</c> we accepted.</summary>
    public string? MovedToUri { get; set; }

    /// <summary>
    /// When a <c>Move</c> from this actor last moved people here to follow its target. Another is ignored for
    /// <see cref="Options.AccountOptions.IncomingMoveCooldownDays"/>, as Mastodon does.
    /// </summary>
    public DateTimeOffset? MoveHandledUtc { get; set; }
    public DateTimeOffset FetchedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// When to look next for rows this actor left under an id its server has since replaced: a day after that was last
    /// done, sooner if it couldn't be finished. Null until the actor is next fetched.
    /// </summary>
    public DateTimeOffset? OldIdsDueUtc { get; set; }

    /// <summary>
    /// When this id's address was last asked whether it's the old id of another actor with the same handle. Those asked
    /// longest ago go first, so one that doesn't answer can't keep the others from being asked.
    /// </summary>
    public DateTimeOffset? OldIdAskedUtc { get; set; }

    /// <summary>
    /// When its server gave it the id it has now, in place of another. Its posts may have new ids too, so one that looks new
    /// can be one that's stored.
    /// </summary>
    public DateTimeOffset? IdChangedUtc { get; set; }

    public string Handle => $"@{Username}@{Domain}";

    // Custom emoji in the text: see Services.CustomEmojis.AttachAsync.
    string IEmojiText.EmojiDomain => Domain;
    IEnumerable<string?> IEmojiText.EmojiTexts => [DisplayName, Summary];

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public IReadOnlyList<CustomEmoji> Emojis { get; set; } = [];

    /// <summary>Not stored: the emoji its object came with, set when it's parsed (see <see cref="Services.CustomEmojis.KeepAsync"/>).</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public List<EmojiTag> EmojiTags { get; set; } = [];
}
