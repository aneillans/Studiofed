using System.ComponentModel.DataAnnotations.Schema;

namespace Studiofed.Web.Models;

/// <summary>
/// A custom emoji, written <c>:shortcode:</c>: one of this server's own (<see cref="Domain"/> empty), or a copy of
/// another server's, kept as Mastodon keeps them. A remote one waits in the fetch queue (<see cref="FetchDueUtc"/>)
/// until its image is stored here, and shows as text until then.
/// </summary>
public sealed class CustomEmoji
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Without the colons. Case matters, as on Mastodon.</summary>
    public string Shortcode { get; set; } = string.Empty;

    /// <summary>The server it's from, as <see cref="RemoteActor.Domain"/> has it; empty for this server's own.</summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>The stored image's object key; null until a remote one has been fetched.</summary>
    public string? ImageKey { get; set; }
    public string? ContentType { get; set; }

    /// <summary>A still copy of an animated image; null when the image itself is still.</summary>
    public string? StaticKey { get; set; }

    /// <summary>Not rendered or federated while set.</summary>
    public bool Disabled { get; set; }

    /// <summary>Whether the picker offers it. An unlisted one still works when typed.</summary>
    public bool VisibleInPicker { get; set; } = true;

    /// <summary>The picker heading it's under, or null.</summary>
    public string? Category { get; set; }

    /// <summary>Where a remote emoji's image is on its own server.</summary>
    public string? RemoteImageUrl { get; set; }

    /// <summary>When to fetch the image next; null when there's nothing to fetch.</summary>
    public DateTimeOffset? FetchDueUtc { get; set; }
    public int FetchAttempts { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When the image last changed.</summary>
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    // The key is new for each stored image, so these addresses can be cached for good.
    [NotMapped]
    public string? Url => ImageKey is null ? null : $"/api/media/emoji/{Id}/{ImageKey}";

    [NotMapped]
    public string? StaticUrl => StaticKey is null ? Url : $"/api/media/emoji/{Id}/{StaticKey}";
}

/// <summary>An emoji as another server's object describes it (its <c>Emoji</c> tag).</summary>
public sealed record EmojiTag(string Shortcode, string ImageUrl, DateTimeOffset? Updated);

/// <summary>
/// Text that may hold custom emoji. <see cref="Services.CustomEmojis.AttachAsync"/> fills <see cref="Emojis"/>, which
/// responses and federated objects then read.
/// </summary>
public interface IEmojiText
{
    /// <summary>The server whose emoji the text uses; empty for this one.</summary>
    string EmojiDomain { get; }
    IEnumerable<string?> EmojiTexts { get; }
    IReadOnlyList<CustomEmoji> Emojis { get; set; }
}

/// <summary>Text on its own, for places that don't have the whole post or comment.</summary>
public sealed class EmojiText(string domain, params string?[] texts) : IEmojiText
{
    public string EmojiDomain => domain;
    public IEnumerable<string?> EmojiTexts => texts;
    public IReadOnlyList<CustomEmoji> Emojis { get; set; } = [];
}
