namespace Studiofed.Web.Services;

/// <summary>
/// The wide picture across the top of a profile (Mastodon's header, ActivityPub's <c>image</c>). One WebP is kept, at
/// most <see cref="Width"/> wide (Mastodon's header width), so the upload itself is never served. An animated picture
/// stays animated. It's stored under its own key on <c>LocalUser.ImageUrl</c> and served at
/// <see cref="MediaUrls.Header"/>.
/// </summary>
public static class ProfileHeaders
{
    public const int Width = 1500;

    private const string Suffix = ".header.webp";

    /// <summary>
    /// The picture to keep, or null when the upload isn't an image the processor can read. An animation that can't be
    /// kept animated (too many frames, or not decodable as one) is kept as a still.
    /// </summary>
    public static async Task<byte[]?> CreateAsync(IImageProcessor processor, byte[] image, TimeSpan? patience, CancellationToken cancellationToken)
    {
        using var turn = await LargeImages.EnterAsync(processor, image, patience, cancellationToken);
        return (processor.IsAnimated(new MemoryStream(image)) ? processor.CreateAnimatedRendition(image, Width) : null)
            ?? processor.CreateRendition(image, Width);
    }

    /// <summary>Stores the picture and returns the key to keep on the account.</summary>
    public static async Task<string> SaveAsync(IMediaStorage storage, byte[] picture, CancellationToken cancellationToken)
    {
        var key = $"{Guid.NewGuid():N}{Suffix}";
        await storage.SaveObjectAsync(key, picture, "image/webp", cancellationToken);
        return key;
    }

    /// <summary>Deletes a stored header. A failure is logged: it only leaves an unused file.</summary>
    public static async Task DeleteAsync(IMediaStorage storage, string? objectKey, ILogger logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(objectKey))
        {
            return;
        }

        try
        {
            await storage.DeleteAsync(objectKey, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not delete the replaced header {Key}", objectKey);
        }
    }
}
