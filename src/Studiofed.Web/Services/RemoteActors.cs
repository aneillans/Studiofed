using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public interface IRemoteActors
{
    /// <summary>Finds @user@server through WebFinger and fetches their actor. Null when it can't be found.</summary>
    Task<RemoteActor?> ResolveHandleAsync(string username, string domain, CancellationToken cancellationToken = default);

    /// <summary>
    /// The stored actor, refreshed from their server when older than a day or when <paramref name="refresh"/> is set.
    /// Unchanged when that fails, except that an actor whose server answers HTTP 410 is removed, with everything of
    /// theirs, and null comes back.
    /// </summary>
    Task<RemoteActor?> GetAsync(string actorUri, bool refresh = false, CancellationToken cancellationToken = default);

    /// <summary>The actor whose key <paramref name="keyId"/> names (its URL without the fragment), with its public key.</summary>
    Task<RemoteActor?> GetByKeyIdAsync(string keyId, bool refresh = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the actor is stored here: anything kept about a remote actor (posts, follows, likes, comments) came
    /// in under their verified signature, which stored them. The default (for test doubles) says yes.
    /// </summary>
    Task<bool> IsKnownAsync(string actorUri, CancellationToken cancellationToken = default) => Task.FromResult(true);

    /// <summary>
    /// Fetches an ActivityPub object by its id (signed when <c>Federation:SignedFetch</c> is on), or null if it
    /// can't be fetched. The caller decides whether to trust what comes back.
    /// </summary>
    Task<JsonDocument?> FetchObjectAsync(string uri, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the object's own server says it's gone: HTTP 404 or 410, or a Tombstone. False when it's still there
    /// or the server can't be reached, so a failed fetch never counts as a deletion.
    /// </summary>
    Task<bool> IsGoneAsync(string uri, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>
    /// Fetches an Atom feed's text (unsigned, as a feed reader would), or null if there isn't one. Used when an
    /// account's outbox lists no posts, as Pixelfed's never does. The default (for test doubles) finds none.
    /// </summary>
    Task<string?> FetchFeedAsync(string url, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
}

/// <summary>
/// Fetches and stores remote actors. Fetches are signed with the instance admin's key, since servers in
/// Mastodon's secure mode refuse unsigned ones, and an actor is only accepted when its id is on the host it
/// was fetched from.
/// </summary>
public sealed partial class RemoteActors(
    AppDbContext db,
    IHttpClientFactory httpClientFactory,
    IInstanceActor instanceActor,
    IActivityPubSignatureService signatures,
    IHttpContextAccessor httpContextAccessor,
    PublicUrls urls,
    IOptions<FederationOptions> options,
    ILogger<RemoteActors> logger) : IRemoteActors
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);
    private const string ActivityJson = "application/activity+json, application/ld+json; profile=\"https://www.w3.org/ns/activitystreams\"";

    public async Task<RemoteActor?> ResolveHandleAsync(string username, string domain, CancellationToken cancellationToken = default)
    {
        username = username.Trim().TrimStart('@');
        domain = domain.Trim().ToLowerInvariant();
        if (username.Length == 0 || !HostPattern().IsMatch(domain))
        {
            return null;
        }

        var known = await db.RemoteActors.FirstOrDefaultAsync(x => x.Username.ToLower() == username.ToLower() && x.Domain == domain, cancellationToken);
        if (known is not null && DateTimeOffset.UtcNow - known.FetchedUtc < StaleAfter)
        {
            return known;
        }

        // Plain http is only tried for servers on the local network (development between instances).
        string? actorUri = null;
        foreach (var scheme in options.Value.AllowLocalNetwork ? new[] { "https", "http" } : ["https"])
        {
            var webFinger = $"{scheme}://{domain}/.well-known/webfinger?resource={Uri.EscapeDataString($"acct:{username}@{domain}")}";
            using var document = await FetchJsonAsync(webFinger, "application/jrd+json, application/json", signed: false, cancellationToken);
            actorUri = document is null ? null : SelfLink(document.RootElement);
            if (actorUri is not null)
            {
                break;
            }
        }

        // A deleted account has no WebFinger either, so a stored one is asked for by its id.
        actorUri ??= known?.Uri;
        return actorUri is null ? null : await GetAsync(actorUri, refresh: true, cancellationToken);
    }

    public async Task<RemoteActor?> GetAsync(string actorUri, bool refresh = false, CancellationToken cancellationToken = default)
    {
        var known = await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == actorUri, cancellationToken);
        if (known is not null && !refresh && DateTimeOffset.UtcNow - known.FetchedUtc < StaleAfter)
        {
            return known;
        }

        if (!Uri.TryCreate(actorUri, UriKind.Absolute, out var uri) || !AllowedScheme(uri))
        {
            return known;
        }

        var (fetched, status) = await FetchAsync(actorUri, ActivityJson, signed: options.Value.SignedFetch, cancellationToken);
        using var document = fetched;
        // As Mastodon does: only a 410 says the account was deleted. A 404 can be a server set up wrongly.
        if (known is not null && status == System.Net.HttpStatusCode.Gone)
        {
            await RemoveAsync(db, known, cancellationToken);
            logger.LogInformation("Removed {Actor}: its server says it's gone", known.Uri);
            return null;
        }

        var parsed = document is null ? null : Parse(document.RootElement, uri);
        if (parsed is null)
        {
            return known;
        }

        var actor = known ?? await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == parsed.Uri, cancellationToken);
        if (actor is null)
        {
            db.RemoteActors.Add(parsed);
            actor = parsed;
        }
        else
        {
            Copy(parsed, actor);
        }

        await db.SaveChangesAsync(cancellationToken);
        await CustomEmojis.KeepAsync(db, parsed.Domain, parsed.EmojiTags, cancellationToken);
        return actor;
    }

    public async Task<RemoteActor?> GetByKeyIdAsync(string keyId, bool refresh = false, CancellationToken cancellationToken = default)
    {
        if (!refresh)
        {
            var known = await db.RemoteActors.FirstOrDefaultAsync(x => x.PublicKeyId == keyId, cancellationToken);
            if (known?.PublicKeyPem is not null && DateTimeOffset.UtcNow - known.FetchedUtc < StaleAfter)
            {
                return known;
            }
        }

        if (!Uri.TryCreate(keyId, UriKind.Absolute, out var keyUri))
        {
            return null;
        }

        var actorUri = new UriBuilder(keyUri) { Fragment = string.Empty }.Uri.ToString();
        var actor = await GetAsync(actorUri, refresh: true, cancellationToken);
        return actor?.PublicKeyId == keyId ? actor : null;
    }

    public Task<bool> IsKnownAsync(string actorUri, CancellationToken cancellationToken = default)
        => db.RemoteActors.AnyAsync(x => x.Uri == actorUri, cancellationToken);

    /// <summary>
    /// Reads an actor document. Returns null unless it's an actor with an inbox whose id is on the host we
    /// fetched it from (so one server can't publish an actor for another).
    /// </summary>
    public static RemoteActor? Parse(JsonElement root, Uri fetchedFrom)
    {
        var id = Text(root, "id");
        var inbox = Text(root, "inbox");
        if (id is null || inbox is null || !Uri.TryCreate(id, UriKind.Absolute, out var idUri)
            || !string.Equals(idUri.Authority, fetchedFrom.Authority, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var type = Text(root, "type") ?? "Person";
        if (type is not ("Person" or "Service" or "Application" or "Group" or "Organization"))
        {
            return null;
        }

        string? keyId = null, keyPem = null;
        if (root.TryGetProperty("publicKey", out var key) && key.ValueKind == JsonValueKind.Object)
        {
            keyId = Text(key, "id");
            keyPem = Text(key, "publicKeyPem");
            var owner = Text(key, "owner");
            if (owner is not null && owner != id)
            {
                keyId = keyPem = null;
            }
        }

        var username = Text(root, "preferredUsername") ?? idUri.Segments.LastOrDefault()?.Trim('/') ?? "unknown";
        var summary = Limit(ActivityPubText.FromHtml(Text(root, "summary")), 2000) ?? string.Empty;
        return new RemoteActor
        {
            Uri = id,
            Type = type,
            Username = username,
            Domain = idUri.Authority.ToLowerInvariant(),
            DisplayName = Limit(Text(root, "name"), 200) is { Length: > 0 } name ? name : username,
            Summary = summary,
            // Actors have no Mention tags (Mastodon's carry only emoji), so the bio's mention links say who's meant.
            SummaryMentions = RemoteMentions.Of(root, id, idUri.Authority.ToLowerInvariant(), Text(root, "summary"), summary),
            AvatarUrl = HttpsUrl(LinkUrl(root, "icon")),
            HeaderUrl = HttpsUrl(LinkUrl(root, "image")),
            ProfileUrl = HttpsUrl(LinkUrl(root, "url")) ?? id,
            Inbox = inbox,
            SharedInbox = root.TryGetProperty("endpoints", out var endpoints) && endpoints.ValueKind == JsonValueKind.Object ? Text(endpoints, "sharedInbox") : null,
            FollowersUrl = Text(root, "followers"),
            OutboxUrl = Text(root, "outbox"),
            PublicKeyId = keyId,
            PublicKeyPem = keyPem,
            ManuallyApprovesFollowers = root.TryGetProperty("manuallyApprovesFollowers", out var locked) && locked.ValueKind == JsonValueKind.True,
            AlsoKnownAs = Ids(root, "alsoKnownAs"),
            MovedToUri = Ids(root, "movedTo").FirstOrDefault(),
            FetchedUtc = DateTimeOffset.UtcNow,
            EmojiTags = CustomEmojis.TagsOf(root)
        };
    }

    /// <summary>The actor URL in a WebFinger document: the self link of an ActivityPub type.</summary>
    public static string? SelfLink(JsonElement root)
    {
        if (!root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var link in links.EnumerateArray())
        {
            var type = Text(link, "type") ?? string.Empty;
            if (Text(link, "rel") == "self" && (type.StartsWith("application/activity+json", StringComparison.Ordinal) || type.StartsWith("application/ld+json", StringComparison.Ordinal)))
            {
                return Text(link, "href");
            }
        }

        return null;
    }

    public async Task<JsonDocument?> FetchObjectAsync(string uri, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var target) || !AllowedScheme(target))
        {
            return null;
        }

        return await FetchJsonAsync(target.ToString(), ActivityJson, options.Value.SignedFetch, cancellationToken);
    }

    public async Task<bool> IsGoneAsync(string uri, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var target) || !AllowedScheme(target))
        {
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.TryAddWithoutValidation("Accept", ActivityJson);
            if (options.Value.SignedFetch)
            {
                await SignAsync(request, target, cancellationToken);
            }

            using var response = await httpClientFactory.CreateClient("federation").SendAsync(request, cancellationToken);
            if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
            {
                return true;
            }

            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (body.Length > 1_000_000)
            {
                return false;
            }

            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() == "Tombstone";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            logger.LogInformation(ex, "Checking whether {Url} is gone failed", uri);
            return false;
        }
    }

    public async Task<string?> FetchFeedAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || !AllowedScheme(target))
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.TryAddWithoutValidation("Accept", "application/atom+xml");
            using var response = await httpClientFactory.CreateClient("federation").SendAsync(request, cancellationToken);
            var type = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (!response.IsSuccessStatusCode || !type.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return body.Length > 1_000_000 ? null : body;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogInformation(ex, "Fetching the feed {Url} failed", url);
            return null;
        }
    }

    private bool AllowedScheme(Uri uri) => uri.Scheme == Uri.UriSchemeHttps || (options.Value.AllowLocalNetwork && uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>
    /// Removes a stored actor with everything of theirs: posts, boosts, follows in either direction, comments and
    /// likes. Blocks and reports of the account stay.
    /// </summary>
    public static async Task RemoveAsync(AppDbContext db, RemoteActor actor, CancellationToken cancellationToken = default)
    {
        await RemotePosts.ForgetAccountAsync(db, actor.Uri, cancellationToken);
        db.Comments.RemoveRange(db.Comments.Where(x => x.RemoteActorId == actor.Uri));
        db.LikeActivities.RemoveRange(db.LikeActivities.Where(x => x.RemoteActorId == actor.Uri));
        db.AnnounceActivities.RemoveRange(db.AnnounceActivities.Where(x => x.RemoteActorId == actor.Uri));
        db.RemoteActors.Remove(actor);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<JsonDocument?> FetchJsonAsync(string url, string accept, bool signed, CancellationToken cancellationToken)
        => (await FetchAsync(url, accept, signed, cancellationToken)).Document;

    // The status is null when the server gave no answer.
    private async Task<(JsonDocument? Document, System.Net.HttpStatusCode? Status)> FetchAsync(string url, string accept, bool signed, CancellationToken cancellationToken)
    {
        try
        {
            var target = new Uri(url);
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            if (signed)
            {
                await SignAsync(request, target, cancellationToken);
            }

            using var response = await httpClientFactory.CreateClient("federation").SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("Fetching {Url} returned HTTP {Status}", url, (int)response.StatusCode);
                return (null, response.StatusCode);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return (body.Length > 1_000_000 ? null : JsonDocument.Parse(body), response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            logger.LogInformation(ex, "Fetching {Url} failed", url);
            return (null, null);
        }
    }

    // Signed as the instance actor (/actor). Needs a public address for the key id: the configured base URL
    // or the current request's. Without either (a background job with no base URL) the fetch goes unsigned.
    private async Task SignAsync(HttpRequestMessage request, Uri target, CancellationToken cancellationToken)
    {
        var httpRequest = httpContextAccessor.HttpContext?.Request;
        var baseUrl = urls.BaseUrl ?? (httpRequest is null ? null : urls.Base(httpRequest));
        if (baseUrl is null)
        {
            return;
        }

        var key = await instanceActor.GetKeyAsync(cancellationToken);

        var host = target.IsDefaultPort ? target.Host : $"{target.Host}:{target.Port}";
        var date = DateTimeOffset.UtcNow.ToString("R");
        request.Headers.TryAddWithoutValidation("Date", date);
        request.Headers.TryAddWithoutValidation("Signature",
            signatures.SignGet(key.PrivateKeyPem, target.PathAndQuery, host, date, $"{baseUrl}{InstanceActor.Path}#main-key"));
    }

    private static void Copy(RemoteActor from, RemoteActor to)
    {
        to.Type = from.Type;
        to.Username = from.Username;
        to.Domain = from.Domain;
        to.DisplayName = from.DisplayName;
        to.Summary = from.Summary;
        to.SummaryMentions = from.SummaryMentions;
        to.AvatarUrl = from.AvatarUrl;
        to.HeaderUrl = from.HeaderUrl;
        to.ProfileUrl = from.ProfileUrl;
        to.Inbox = from.Inbox;
        to.SharedInbox = from.SharedInbox;
        to.FollowersUrl = from.FollowersUrl;
        to.OutboxUrl = from.OutboxUrl;
        to.PublicKeyId = from.PublicKeyId;
        to.PublicKeyPem = from.PublicKeyPem;
        to.ManuallyApprovesFollowers = from.ManuallyApprovesFollowers;
        to.AlsoKnownAs = from.AlsoKnownAs;
        to.MovedToUri = from.MovedToUri ?? to.MovedToUri;
        to.FetchedUtc = from.FetchedUtc;
    }

    // alsoKnownAs and movedTo: an id, an object with one, or an array of either. At most 20, absolute https or http.
    private static List<string> Ids(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return [];
        }

        var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];
        return items
            .Select(x => x.ValueKind switch
            {
                JsonValueKind.String => x.GetString(),
                JsonValueKind.Object => Text(x, "id"),
                _ => null
            })
            .Where(x => Uri.TryCreate(x, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) && x!.Length <= 2048)
            .Select(x => x!)
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToList();
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    // icon and url can be a string, a Link/Image object, or an array of either.
    private static string? LinkUrl(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }

        var first = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().FirstOrDefault() : value;
        return first.ValueKind switch
        {
            JsonValueKind.String => first.GetString(),
            JsonValueKind.Object => Text(first, "url") ?? Text(first, "href") ?? (first.TryGetProperty("url", out var inner) ? LinkUrl(first, "url") : null),
            _ => null
        };
    }

    // Avatars and profile links end up in <img src> and <a href>, so only web URLs are kept.
    private static string? HttpsUrl(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri.ToString() : null;

    private static string? Limit(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];

    [System.Text.RegularExpressions.GeneratedRegex(@"^[a-z0-9-]+(\.[a-z0-9-]+)*(:\d{1,5})?$")]
    private static partial System.Text.RegularExpressions.Regex HostPattern();
}
