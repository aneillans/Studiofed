namespace Studiofed.Web.Models;

/// <summary>Who sees an announcement: everyone, signed out too, or only people signed in.</summary>
public enum AnnouncementAudience
{
    Public,
    Users,
}

/// <summary>
/// A site-wide notice written by an admin, in Markdown, shown as a banner between <see cref="StartsUtc"/> and
/// <see cref="EndsUtc"/> (either open-ended) until each person dismisses it. Mastodon's announcements, which this also
/// serves to Mastodon apps.
/// </summary>
public sealed class Announcement
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Markdown { get; set; } = string.Empty;
    public AnnouncementAudience Audience { get; set; }
    public DateTimeOffset? StartsUtc { get; set; }
    public DateTimeOffset? EndsUtc { get; set; }
    public DateTimeOffset PublishedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A signed-in user has read an announcement and doesn't want to see it again.</summary>
public sealed class AnnouncementDismissal
{
    public Guid AnnouncementId { get; set; }
    public Announcement? Announcement { get; set; }
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }
    public DateTimeOffset DismissedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public static class AnnouncementLimits
{
    public const int MaxLength = 5_000;
}
