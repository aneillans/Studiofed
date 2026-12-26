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

    /// <summary>Whether the actor is blocked here, or their server (or a domain above it) is suspended.</summary>
    public static async Task<bool> IsBlockedAsync(AppDbContext db, string actor, CancellationToken cancellationToken)
    {
        if (await db.BlockedUsers.AnyAsync(x => x.RemoteActorId == actor && !x.ShadowSilence, cancellationToken))
        {
            return true;
        }

        return await DomainBlocks.IsSuspendedAsync(db, actor, cancellationToken);
    }

    /// <summary>
    /// Whether the actor, or their server, is limited here: their follows need approval even where follows are approved
    /// automatically, and <see cref="Timelines.PublicAsync"/> leaves their posts out.
    /// </summary>
    public static async Task<bool> IsLimitedAsync(AppDbContext db, string actor, CancellationToken cancellationToken)
        => await db.BlockedUsers.AnyAsync(x => x.RemoteActorId == actor && x.ShadowSilence, cancellationToken)
           || (await DomainBlocks.RuleForAsync(db, actor, cancellationToken))?.Severity == DomainBlockSeverity.Silence;

    /// <summary>Which of these actors <see cref="IsBlockedAsync"/> and <see cref="IsLimitedAsync"/> hold for, asked together.</summary>
    public static async Task<(HashSet<string> Blocked, HashSet<string> Limited)> RestrictedAsync(AppDbContext db, IReadOnlyCollection<string> actors, CancellationToken cancellationToken)
    {
        HashSet<string> blocked = [];
        HashSet<string> limited = [];
        if (actors.Count == 0)
        {
            return (blocked, limited);
        }

        foreach (var row in await db.BlockedUsers.AsNoTracking().Where(x => actors.Contains(x.RemoteActorId)).ToListAsync(cancellationToken))
        {
            (row.ShadowSilence ? limited : blocked).Add(row.RemoteActorId);
        }

        foreach (var server in actors.GroupBy(DomainOf).Where(x => x.Key is not null))
        {
            switch ((await DomainBlocks.RuleForAsync(db, server.Key, cancellationToken))?.Severity)
            {
                case DomainBlockSeverity.Suspend:
                    blocked.UnionWith(server);
                    break;
                case DomainBlockSeverity.Silence:
                    limited.UnionWith(server);
                    break;
            }
        }

        return (blocked, limited);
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

    /// <summary>
    /// A JSON object from another server, or null for anything else. Strings that aren't valid text (half a surrogate
    /// pair) parse, but throw once they're read, so they're looked for here.
    /// </summary>
    public static JsonDocument? ParseObject(string json)
    {
        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                ReadStrings(document.RootElement);
                return document;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not usable: null, below.
        }

        document?.Dispose();
        return null;
    }

    private static void ReadStrings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                _ = element.GetString();
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    ReadStrings(item);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    ReadStrings(property.Value);
                }

                break;
        }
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

    /// <summary>When an object says it was last edited (its "updated"), but never later than now; null when it doesn't say.</summary>
    public static DateTimeOffset? EditTimeOf(JsonElement obj)
        => DateTimeOffset.TryParse(Text(obj, "updated"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _)
            ? TimeOr(obj, "updated", DateTimeOffset.UtcNow)
            : null;

    /// <summary>
    /// Whether an edit is older than the one already applied, as when deliveries arrive out of order. As on Mastodon,
    /// it's ignored then, and applied when either has no time.
    /// </summary>
    public static bool IsOutdated(JsonElement obj, DateTimeOffset? applied) => EditTimeOf(obj) < applied;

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
