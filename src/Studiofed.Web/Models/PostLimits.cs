namespace Studiofed.Web.Models;

/// <summary>Text limits for posts, matched by the SPA's upload and edit forms (src/config/postOptions.js).</summary>
public static class PostLimits
{
    public const int MaxCaptionLength = 2200;
    public const int MaxAltTextLength = 1500;
    public const int MaxCommentLength = 1000;

    /// <summary>Content warnings on posts and comments, ours and other servers' alike (longer ones from elsewhere are cut).</summary>
    public const int MaxContentWarningLength = 500;

    /// <summary>Comments from other servers are cut to this length; their own limits differ from ours.</summary>
    public const int RemoteCommentLength = 5000;
}

/// <summary>
/// Body of PATCH /api/images/{id}. Omitted fields stay as they are; an empty caption, alt text or content warning clears it.
/// <paramref name="AltText"/> is the first image's; <paramref name="Media"/> sets any image's alt text by id.
/// A content warning keeps the post sensitive whatever <paramref name="Sensitive"/> says. <paramref name="License"/>
/// is a licence code such as cc-by-nc (see PhotoLicenses).
/// </summary>
public sealed record UpdatePostRequest(
    string? Caption,
    string? AltText,
    string[]? Tags,
    string? Visibility,
    MediaAltTextEdit[]? Media = null,
    bool? Sensitive = null,
    string? ContentWarning = null,
    string? License = null);

public sealed record MediaAltTextEdit(Guid Id, string? AltText);
