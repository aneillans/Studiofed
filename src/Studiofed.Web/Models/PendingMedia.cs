namespace Studiofed.Web.Models;

/// <summary>
/// An image uploaded through the Mastodon API (POST /api/v2/media) and not yet in a post. Mastodon apps upload each
/// image first and post them by id; the post takes the image, and this goes. Left unused, it's removed a day later.
/// The file is kept in storage at <see cref="ObjectKey"/>, already checked and converted as a post's images are.
/// </summary>
public sealed class PendingMedia
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }
    public string ObjectKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;

    /// <summary>The alt text.</summary>
    public string? Description { get; set; }

    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? BlurHash { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
