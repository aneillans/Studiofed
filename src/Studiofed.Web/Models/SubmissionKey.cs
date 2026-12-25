namespace Studiofed.Web.Models;

/// <summary>
/// The Idempotency-Key a post or comment was made with, saved with it, so that a repeat of the request (its answer was
/// lost, say) finds what the first one made. Kept for a day (see <see cref="Services.SubmissionKeys"/>), and past the
/// deletion of what it made, so a late repeat doesn't bring that back.
/// </summary>
public sealed class SubmissionKey
{
    public const int MaxLength = 255;

    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }
    public string Key { get; set; } = string.Empty;

    /// <summary>The post or comment it made.</summary>
    public Guid ItemId { get; set; }

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
