using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>An announcement as the banner shows it. <c>Read</c> is whether the viewer dismissed it (false signed out).</summary>
public sealed record AnnouncementView(
    Guid Id,
    string Html,
    string Audience,
    DateTimeOffset? StartsUtc,
    DateTimeOffset? EndsUtc,
    DateTimeOffset PublishedUtc,
    DateTimeOffset UpdatedUtc,
    bool Read);

/// <summary>An announcement as the admin page lists it, with its Markdown to edit.</summary>
public sealed record AnnouncementAdminView(
    Guid Id,
    string Markdown,
    string Html,
    string Audience,
    DateTimeOffset? StartsUtc,
    DateTimeOffset? EndsUtc,
    DateTimeOffset PublishedUtc,
    DateTimeOffset UpdatedUtc);

/// <summary><c>Audience</c> is <c>public</c> or <c>users</c>; either date may be left out.</summary>
public sealed record AnnouncementEdit(string? Markdown, string? Audience, DateTimeOffset? StartsUtc, DateTimeOffset? EndsUtc);

/// <summary>Mastodon's Announcement entity. Studiofed has no reactions, mentions, statuses or tags on announcements.</summary>
public sealed record MastodonAnnouncement(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("starts_at")] string? StartsAt,
    [property: JsonPropertyName("ends_at")] string? EndsAt,
    [property: JsonPropertyName("all_day")] bool AllDay,
    [property: JsonPropertyName("published_at")] string PublishedAt,
    [property: JsonPropertyName("updated_at")] string UpdatedAt,
    [property: JsonPropertyName("read")] bool Read,
    [property: JsonPropertyName("mentions")] object[] Mentions,
    [property: JsonPropertyName("statuses")] object[] Statuses,
    [property: JsonPropertyName("tags")] object[] Tags,
    [property: JsonPropertyName("emojis")] object[] Emojis,
    [property: JsonPropertyName("reactions")] object[] Reactions,
    [property: JsonPropertyName("reactions_allowed")] bool ReactionsAllowed);

/// <summary>
/// Site-wide announcements: admins write them, and each one shows to everyone (public) or only to people signed in
/// (users) while it's within its dates, until the person dismisses it. Signed-out visitors' dismissals are kept by
/// their browser.
/// </summary>
public sealed class Announcements(AppDbContext db)
{
    public async Task<IReadOnlyList<AnnouncementAdminView>> ListAllAsync(CancellationToken cancellationToken = default)
        => (await db.Announcements.AsNoTracking().OrderByDescending(x => x.PublishedUtc).ToListAsync(cancellationToken))
            .Select(AdminView)
            .ToList();

    /// <summary>
    /// The announcements showing now to <paramref name="viewerId"/> (null when signed out), newest first. Ones the
    /// viewer dismissed are left out unless <paramref name="withDismissed"/>.
    /// </summary>
    public async Task<IReadOnlyList<AnnouncementView>> ActiveAsync(
        Guid? viewerId,
        bool withDismissed = false,
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var showing = await db.Announcements.AsNoTracking()
            .Where(x => (x.StartsUtc == null || x.StartsUtc <= at) && (x.EndsUtc == null || x.EndsUtc > at))
            .Where(x => viewerId != null || x.Audience == AnnouncementAudience.Public)
            .OrderByDescending(x => x.PublishedUtc)
            .ToListAsync(cancellationToken);

        var dismissed = viewerId is { } id
            ? (await db.AnnouncementDismissals.AsNoTracking()
                .Where(x => x.LocalUserId == id)
                .Select(x => x.AnnouncementId)
                .ToListAsync(cancellationToken)).ToHashSet()
            : [];

        return showing
            .Where(x => withDismissed || !dismissed.Contains(x.Id))
            .Select(x => new AnnouncementView(
                x.Id, PolicyMarkdown.ToHtml(x.Markdown), AudienceName(x.Audience), x.StartsUtc, x.EndsUtc, x.PublishedUtc, x.UpdatedUtc, dismissed.Contains(x.Id)))
            .ToList();
    }

    public static string? Validate(AnnouncementEdit edit)
    {
        var text = edit.Markdown?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return "An announcement needs some text.";
        }

        if (text.Length > AnnouncementLimits.MaxLength)
        {
            return $"An announcement can be at most {AnnouncementLimits.MaxLength} characters.";
        }

        if (ParseAudience(edit.Audience) is null)
        {
            return "The audience must be public or users.";
        }

        return edit.StartsUtc is { } starts && edit.EndsUtc is { } ends && ends <= starts
            ? "An announcement must end after it starts."
            : null;
    }

    public async Task<(AnnouncementAdminView? Announcement, string? Error)> AddAsync(AnnouncementEdit edit, CancellationToken cancellationToken = default)
    {
        if (Validate(edit) is { } error)
        {
            return (null, error);
        }

        var announcement = new Announcement();
        Apply(announcement, edit);
        db.Announcements.Add(announcement);
        await db.SaveChangesAsync(cancellationToken);
        return (AdminView(announcement), null);
    }

    /// <summary>Null when there's no such announcement. Who already dismissed it doesn't see it again.</summary>
    public async Task<(AnnouncementAdminView? Announcement, string? Error)> UpdateAsync(Guid id, AnnouncementEdit edit, CancellationToken cancellationToken = default)
    {
        if (Validate(edit) is { } error)
        {
            return (null, error);
        }

        var announcement = await db.Announcements.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (announcement is null)
        {
            return (null, null);
        }

        Apply(announcement, edit);
        announcement.UpdatedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return (AdminView(announcement), null);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var announcement = await db.Announcements.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (announcement is null)
        {
            return false;
        }

        db.Announcements.Remove(announcement);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Marks the announcement read for the user. False when there's no such announcement; dismissing twice is fine.</summary>
    public async Task<bool> DismissAsync(Guid id, Guid userId, CancellationToken cancellationToken = default)
    {
        if (!await db.Announcements.AnyAsync(x => x.Id == id, cancellationToken))
        {
            return false;
        }

        if (!await db.AnnouncementDismissals.AnyAsync(x => x.AnnouncementId == id && x.LocalUserId == userId, cancellationToken))
        {
            db.AnnouncementDismissals.Add(new AnnouncementDismissal { AnnouncementId = id, LocalUserId = userId });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Dismissed twice at once: the other request saved it.
            }
        }

        return true;
    }

    public static MastodonAnnouncement ToMastodon(AnnouncementView x) => new(
        x.Id.ToString(),
        x.Html,
        MastodonTime(x.StartsUtc),
        MastodonTime(x.EndsUtc),
        false,
        MastodonTime(x.PublishedUtc)!,
        MastodonTime(x.UpdatedUtc)!,
        x.Read,
        [], [], [], [], [],
        false);

    private static string? MastodonTime(DateTimeOffset? time)
        => time?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static void Apply(Announcement announcement, AnnouncementEdit edit)
    {
        announcement.Markdown = edit.Markdown!.Trim();
        announcement.Audience = ParseAudience(edit.Audience)!.Value;
        announcement.StartsUtc = edit.StartsUtc?.ToUniversalTime();
        announcement.EndsUtc = edit.EndsUtc?.ToUniversalTime();
    }

    private static AnnouncementAdminView AdminView(Announcement x) => new(
        x.Id, x.Markdown, PolicyMarkdown.ToHtml(x.Markdown), AudienceName(x.Audience), x.StartsUtc, x.EndsUtc, x.PublishedUtc, x.UpdatedUtc);

    private static AnnouncementAudience? ParseAudience(string? audience) => audience?.Trim().ToLowerInvariant() switch
    {
        "public" => AnnouncementAudience.Public,
        "users" => AnnouncementAudience.Users,
        _ => null,
    };

    private static string AudienceName(AnnouncementAudience audience) => audience == AnnouncementAudience.Users ? "users" : "public";
}
