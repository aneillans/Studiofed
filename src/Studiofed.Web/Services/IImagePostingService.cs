using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IImagePostingService
{
    /// <summary>
    /// Stores the images in the order given (the first is the cover), saves the post and federates it. A null
    /// <paramref name="license"/> means the owner's default licence. <paramref name="saving"/> is called with the post's
    /// id just before the save: what it changes in the database is saved with the post or not at all. Throws
    /// <see cref="UnreadableImageException"/> for an image whose format was checked but whose data can't be decoded.
    /// </summary>
    Task<ImagePost> CreatePostAsync(
        HttpRequest request,
        string username,
        string caption,
        IReadOnlyList<NewMedia> media,
        PostVisibility visibility = PostVisibility.Public,
        IReadOnlyList<string>? tags = null,
        PostSensitivity? sensitivity = null,
        PhotoLicense? license = null,
        Action<Guid>? saving = null,
        CancellationToken cancellationToken = default);

    /// <summary>Applies the owner's edits and federates them to the servers that hold, lose or gain the post.</summary>
    Task<ImagePost> UpdatePostAsync(HttpRequest request, ImagePost post, PostEdits edits, CancellationToken cancellationToken = default);

    /// <summary>Removes the post, its likes, shares and stored images, and sends a Delete to the servers that held it.</summary>
    Task DeletePostAsync(HttpRequest request, ImagePost post, CancellationToken cancellationToken = default);
}

/// <summary>
/// One image for a new post. Width, height and blurhash from the client are used only when the file can't
/// be decoded; the file is the authority on its own size.
/// </summary>
/// <param name="ContentType">The format the file's bytes decode as, checked by the caller; stored in place of what the upload claimed.</param>
public sealed record NewMedia(IFormFile File, string? AltText = null, int? Width = null, int? Height = null, string? BlurHash = null, string? ContentType = null);

/// <summary>An image that looks like one from its first bytes, but can't be decoded: no copy of it could be shown.</summary>
public sealed class UnreadableImageException(string fileName) : Exception(MessageFor(fileName))
{
    public static string MessageFor(string fileName) => $"{fileName} couldn't be read. The file may be damaged.";
}

/// <summary>
/// Owner edits to a post. Null leaves a field unchanged; an empty alt text clears it. <paramref name="AltText"/>
/// is the first image's; <paramref name="MediaAltTexts"/> sets any image's by id.
/// </summary>
public sealed record PostEdits(
    string? Caption = null,
    string? AltText = null,
    IReadOnlyList<string>? Tags = null,
    PostVisibility? Visibility = null,
    IReadOnlyDictionary<Guid, string>? MediaAltTexts = null,
    bool? Sensitive = null,
    string? ContentWarning = null,
    PhotoLicense? License = null);

/// <summary>A new post's sensitive flag and content warning (see <see cref="ImagePost.SetSensitivity"/>).</summary>
public sealed record PostSensitivity(bool Sensitive, string? ContentWarning = null);

