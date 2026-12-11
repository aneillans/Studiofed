namespace Studiofed.Web.Models;

/// <summary>How an album gets its posts.</summary>
public enum AlbumKind
{
    /// <summary>The owner picks the posts and their order.</summary>
    Manual,

    /// <summary>Every post of the owner's that carries all of the album's tags, newest first.</summary>
    Tags
}

/// <summary>
/// A named set of one account's own posts, like Pixelfed's collections. Albums only ever hold their owner's posts,
/// and show each viewer the posts that viewer may see. They're local: nothing about them is federated.
/// </summary>
public sealed class Album
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OwnerId { get; set; }
    public LocalUser? Owner { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public AlbumKind Kind { get; set; }

    /// <summary>For a <see cref="AlbumKind.Tags"/> album, the tags a post must all carry (normalized, 1 to 10).</summary>
    public List<string> Tags { get; set; } = [];

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<AlbumItem> Items { get; set; } = [];

    /// <summary>
    /// For an album copied from a collection on a Pixelfed server that keeps running (import-pixelfed --posts-only),
    /// the collection's address there (https://pixelfed.example/c/{id}), so running the copy again skips it.
    /// </summary>
    public string? ImportedFrom { get; set; }
}

/// <summary>A post in a <see cref="AlbumKind.Manual"/> album, at its place in the owner's order.</summary>
public sealed class AlbumItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AlbumId { get; set; }
    public Guid PostId { get; set; }
    public ImagePost? Post { get; set; }
    public int Position { get; set; }
    public DateTimeOffset AddedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public static class AlbumLimits
{
    /// <summary>Pixelfed's limits for a collection's title and description.</summary>
    public const int MaxTitleLength = 50;
    public const int MaxDescriptionLength = 500;
}
