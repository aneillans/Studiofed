namespace Studiofed.Web.Services;

/// <summary>
/// Builds the application-domain URLs used to serve media. Storage addresses are never exposed to clients.
/// </summary>
public static class MediaUrls
{
    private const string LegacyObjectPrefix = "/api/media/object/";

    /// <summary>A post's first image.</summary>
    public static string Post(Guid postId) => $"/api/media/{postId}";

    /// <summary>One image of a post.</summary>
    public static string PostMedia(Guid postId, Guid mediaId) => $"/api/media/{postId}/{mediaId}";

    public static string Avatar(string username) => $"/api/users/{Uri.EscapeDataString(username)}/avatar";

    public static string Header(string username) => $"/api/users/{Uri.EscapeDataString(username)}/header";

    private static string AvatarVersion(string storedIconUrl)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(storedIconUrl)))[..10];

    public static bool IsExternal(string? url)
        => url is not null
           && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns the public avatar URL for a user, or the external URL as-is, or <c>null</c> when there is no avatar.
    /// </summary>
    public static string? ResolveAvatarUrl(string username, string? storedIconUrl)
    {
        if (string.IsNullOrWhiteSpace(storedIconUrl))
        {
            return null;
        }

        // The version changes with the picture, so the address can be cached for good.
        return IsExternal(storedIconUrl) ? storedIconUrl : $"{Avatar(username)}?v={AvatarVersion(storedIconUrl)}";
    }

    /// <summary>The public address of a user's profile header (stored on <c>ImageUrl</c>), or null when there's none.</summary>
    public static string? ResolveHeaderUrl(string username, string? storedImageUrl)
    {
        if (string.IsNullOrWhiteSpace(storedImageUrl))
        {
            return null;
        }

        return IsExternal(storedImageUrl) ? storedImageUrl : $"{Header(username)}?v={AvatarVersion(storedImageUrl)}";
    }

    /// <summary>
    /// Extracts the storage object key from a stored icon value. Handles raw keys and the legacy
    /// <c>/api/media/object/{key}</c> form. Returns <c>null</c> for external URLs or other app paths.
    /// </summary>
    public static string? ExtractAvatarObjectKey(string? storedIconUrl)
    {
        if (string.IsNullOrWhiteSpace(storedIconUrl) || IsExternal(storedIconUrl))
        {
            return null;
        }

        if (storedIconUrl.StartsWith(LegacyObjectPrefix, StringComparison.Ordinal))
        {
            return storedIconUrl[LegacyObjectPrefix.Length..];
        }

        return storedIconUrl.StartsWith('/') ? null : storedIconUrl;
    }
}
