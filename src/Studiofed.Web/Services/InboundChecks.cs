using System.Globalization;
using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

/// <summary>Checks and JSON readers shared by the handlers of likes and comments from other servers.</summary>
internal static class InboundChecks
{
    public static readonly HashSet<string> PublicAddresses = new(StringComparer.Ordinal)
    {
        ActivityPubJson.PublicAudience,
        "as:Public",
        "Public"
    };

    /// <summary>Whether the actor, or their server, is blocked here.</summary>
    public static async Task<bool> IsBlockedAsync(AppDbContext db, string actor, CancellationToken cancellationToken)
    {
        if (await db.BlockedUsers.AnyAsync(x => x.RemoteActorId == actor, cancellationToken))
        {
            return true;
        }

        return DomainOf(actor) is { } domain && await db.BlockedDomains.AnyAsync(x => x.Domain.ToLower() == domain, cancellationToken);
    }

    /// <summary>
    /// Whether a remote actor may see a local post: anyone for public and unlisted posts, the owner's approved remote
    /// followers for followers-only ones, nobody for private ones.
    /// </summary>
    public static async Task<bool> CanSeeAsync(AppDbContext db, ImagePost post, string actor, CancellationToken cancellationToken)
        => post.Visibility.IsLinkReadable()
           || (post.Visibility == PostVisibility.FollowersOnly
               && await db.FollowRequests.AnyAsync(x => x.LocalUserId == post.OwnerId && x.FollowerUserId == null && x.RemoteActorId == actor && x.Approved && !x.Rejected, cancellationToken));

    /// <summary>
    /// The local post an object id names: /posts/{id} on this server, or the Pixelfed id of an imported post. Null
    /// for anything else.
    /// </summary>
    public static async Task<Guid?> LocalPostIdAsync(AppDbContext db, PublicUrls urls, string? objectId, HttpRequest request, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(objectId, UriKind.Absolute, out var uri)
            || !(urls.IsLocalHost(uri.Authority, request) || urls.IsLocalHost(uri.Host, request)))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments is ["posts", var id])
        {
            return Guid.TryParse(id, out var postId) ? postId : null;
        }

        // Pixelfed's ids are /p/{username}/{id}; only imported posts can have one.
        if (segments is not ["p", _, _])
        {
            return null;
        }

        var legacy = await db.ImagePosts.AsNoTracking()
            .Where(x => x.LegacyUri == objectId)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return legacy;
    }

    public static string? DomainOf(string? uri)
        => Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ? parsed.Host.ToLowerInvariant() : null;

    public static bool SameOrigin(string a, string b)
        => Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
           && string.Equals(x.Authority, y.Authority, StringComparison.OrdinalIgnoreCase);

    public static string? Text(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// A timestamp property in UTC, or <paramref name="now"/> when it is missing, unreadable or in the future.
    /// Senders may give any offset (e.g. +01:00) and Npgsql writes only UTC to timestamptz.
    /// </summary>
    public static DateTimeOffset TimeOr(JsonElement element, string property, DateTimeOffset now)
        => DateTimeOffset.TryParse(Text(element, property), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) && parsed < now
            ? parsed.ToUniversalTime()
            : now;

    /// <summary>A property holding an id: the string itself, or an object's "id".</summary>
    public static string? IdOf(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object => Text(value, "id"),
            _ => null
        };
    }

    /// <summary>A property holding one address or a list of them.</summary>
    public static List<string> Strings(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
        {
            return [];
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array => [.. value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)],
            _ => []
        };
    }
}
