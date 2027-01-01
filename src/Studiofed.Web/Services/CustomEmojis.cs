using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>An emoji in a response, for showing <c>:shortcode:</c> in the text beside it.</summary>
public sealed record EmojiView(string Shortcode, string Url, string StaticUrl)
{
    /// <summary>The emojis of several texts from one server, such as a caption and its author's name.</summary>
    public static IReadOnlyList<EmojiView> From(params IReadOnlyList<CustomEmoji>?[] lists)
        => [.. lists.OfType<IReadOnlyList<CustomEmoji>>().SelectMany(x => x).DistinctBy(x => x.Shortcode).Select(x => new EmojiView(x.Shortcode, x.Url!, x.StaticUrl!))];
}

/// <summary>An emoji as Mastodon's CustomEmoji entity.</summary>
public sealed record MastodonEmoji(
    [property: JsonPropertyName("shortcode")] string Shortcode,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("static_url")] string StaticUrl,
    [property: JsonPropertyName("visible_in_picker")] bool VisibleInPicker,
    [property: JsonPropertyName("category"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category);

/// <summary>What an import did, with the files it couldn't use and why.</summary>
public sealed record EmojiImportResult(int Imported, int Skipped, IReadOnlyList<string> Failed);

public sealed record EmojiImportOptions(string? Prefix = null, string? Suffix = null, string? Category = null, bool Overwrite = false, bool Unlisted = false);

/// <summary>
/// Custom emoji, as Mastodon has them: this server's own, managed by admins, and copies of the ones other servers'
/// posts, comments and profiles use.
/// </summary>
public sealed partial class CustomEmojis(
    AppDbContext db,
    IMediaStorage storage,
    IImageProcessor processor,
    IHttpClientFactory httpClientFactory,
    IOptions<FederationOptions> options,
    ILogger<CustomEmojis> logger)
{
    /// <summary>An image must be smaller than this, as on Mastodon.</summary>
    public const int MaxImageBytes = 256 * 1024;
    public const int MaxShortcodeLength = 128;
    public const int MaxRemoteShortcodeLength = 2048;
    public const int MaxCategoryLength = 100;
    public const int MaxFetchAttempts = 5;
    public const int PageSize = 60;

    // The most emojis kept from one object, and the most pixels in an image (Mastodon's limit for any image).
    private const int MaxTags = 100;
    private const long MaxPixels = 33_177_600;
    private const int StaticWidth = 256;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);
    private static readonly HashSet<string> ContentTypes = new(StringComparer.Ordinal) { "image/png", "image/gif", "image/webp" };

    /// <summary>Mastodon's rule: a shortcode between colons that doesn't touch a letter, digit or another colon. The app's EmojiText follows it too.</summary>
    [GeneratedRegex(@"(?<![\p{L}\p{M}\p{Nd}:]):(?<code>[a-zA-Z0-9_]{2,}):(?![\p{L}\p{M}\p{Nd}:])")]
    public static partial Regex Pattern();

    [GeneratedRegex(@"\A[a-zA-Z0-9_]{2,}\z")]
    private static partial Regex ShortcodeOnly();

    // ---- Showing ----

    /// <summary>
    /// Finds the enabled emojis each item's text uses, from its own server's set. A post brings its author along, and a
    /// comment its local author.
    /// </summary>
    public static async Task AttachAsync(AppDbContext db, IEnumerable<IEmojiText?> items, CancellationToken cancellationToken = default)
    {
        var used = items
            .SelectMany(x => x switch
            {
                ImagePost post => [post, post.Owner],
                RemotePost post => [post, post.RemoteActor],
                Comment comment => [comment, comment.LocalUser],
                _ => new[] { x }
            })
            .OfType<IEmojiText>()
            .Distinct(ReferenceEqualityComparer.Instance).Cast<IEmojiText>()
            .Select(x => (Item: x, Domain: x.EmojiDomain, Codes: x.EmojiTexts.SelectMany(Shortcodes).Distinct().ToList()))
            .ToList();
        var codes = used.SelectMany(x => x.Codes).Distinct().ToList();
        var domains = used.Where(x => x.Codes.Count > 0).Select(x => x.Domain).Distinct().ToList();
        var found = codes.Count == 0
            ? []
            : (await db.CustomEmojis.AsNoTracking()
                .Where(x => domains.Contains(x.Domain) && codes.Contains(x.Shortcode) && !x.Disabled && x.ImageKey != null)
                .ToListAsync(cancellationToken))
                .ToDictionary(x => (x.Domain, x.Shortcode));

        foreach (var (item, domain, itemCodes) in used)
        {
            item.Emojis = [.. itemCodes.Select(code => found.GetValueOrDefault((domain, code))).OfType<CustomEmoji>()];
        }
    }

    public static IEnumerable<string> Shortcodes(string? text)
        => string.IsNullOrEmpty(text) ? [] : Pattern().Matches(text).Select(x => x.Groups["code"].Value);

    /// <summary>The emoji set an actor's text uses: their server, as <see cref="RemoteActor.Domain"/> has it.</summary>
    public static string DomainOf(string? actorUri)
        => Uri.TryCreate(actorUri, UriKind.Absolute, out var uri) ? uri.Authority.ToLowerInvariant() : string.Empty;

    /// <summary>One of this server's emojis as Mastodon federates them, both in an object's tags and at its own address.</summary>
    public static object ToActivityPub(PublicUrls urls, HttpRequest request, CustomEmoji emoji) => new
    {
        id = urls.Absolute(request, $"/emojis/{emoji.Id}"),
        type = "Emoji",
        name = $":{emoji.Shortcode}:",
        updated = emoji.UpdatedUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
        icon = new { type = "Image", mediaType = emoji.ContentType, url = urls.Absolute(request, emoji.Url!) }
    };

    public static MastodonEmoji ToMastodon(PublicUrls urls, HttpRequest request, CustomEmoji emoji)
        => new(emoji.Shortcode, urls.Absolute(request, emoji.Url!), urls.Absolute(request, emoji.StaticUrl!), emoji.VisibleInPicker, emoji.Category);

    /// <summary>This server's enabled emojis that the picker offers.</summary>
    public async Task<IReadOnlyList<CustomEmoji>> ListedAsync(CancellationToken cancellationToken = default)
        => await db.CustomEmojis.AsNoTracking()
            .Where(x => x.Domain == "" && !x.Disabled && x.VisibleInPicker)
            .OrderBy(x => x.Category).ThenBy(x => x.Shortcode)
            .ToListAsync(cancellationToken);

    // ---- Other servers' emojis ----

    /// <summary>The Emoji tags of a remote post, comment or actor.</summary>
    public static List<EmojiTag> TagsOf(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty("tag", out var tag))
        {
            return [];
        }

        var items = tag.ValueKind == JsonValueKind.Array ? tag.EnumerateArray().ToList() : [tag];
        var found = new List<EmojiTag>();
        foreach (var item in items.Where(x => InboundChecks.Text(x, "type") == "Emoji"))
        {
            var shortcode = InboundChecks.Text(item, "name")?.Replace(":", string.Empty, StringComparison.Ordinal);
            var url = item.TryGetProperty("icon", out var icon) ? InboundChecks.Text(icon, "url") : null;
            if (shortcode is { Length: <= MaxRemoteShortcodeLength } && ShortcodeOnly().IsMatch(shortcode)
                && url is { Length: <= 2048 } && Uri.TryCreate(url, UriKind.Absolute, out var parsedUrl)
                && (parsedUrl.Scheme == Uri.UriSchemeHttps || parsedUrl.Scheme == Uri.UriSchemeHttp))
            {
                var updated = DateTimeOffset.TryParse(InboundChecks.Text(item, "updated"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
                    ? parsed.ToUniversalTime()
                    : (DateTimeOffset?)null;
                found.Add(new EmojiTag(shortcode, url, updated));
            }
        }

        return [.. found.DistinctBy(x => x.Shortcode).Take(MaxTags)];
    }

    /// <summary>
    /// Records the emojis a remote object came with and queues the images that are new or have changed. Nothing is kept
    /// from a server that's suspended or blocked with reject media. Call it once the object itself is saved.
    /// </summary>
    public static async Task KeepAsync(AppDbContext db, string domain, IReadOnlyList<EmojiTag> tags, CancellationToken cancellationToken = default)
    {
        if (tags.Count == 0 || domain.Length == 0
            || await DomainBlocks.RuleForAsync(db, $"https://{domain}", cancellationToken) is { Severity: DomainBlockSeverity.Suspend } or { RejectMedia: true })
        {
            return;
        }

        var codes = tags.Select(x => x.Shortcode).ToList();
        var known = await db.CustomEmojis.Where(x => x.Domain == domain && codes.Contains(x.Shortcode)).ToDictionaryAsync(x => x.Shortcode, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var tag in tags)
        {
            if (!known.TryGetValue(tag.Shortcode, out var emoji))
            {
                db.CustomEmojis.Add(new CustomEmoji { Shortcode = tag.Shortcode, Domain = domain, RemoteImageUrl = tag.ImageUrl, FetchDueUtc = now });
            }
            else if (tag.ImageUrl != emoji.RemoteImageUrl
                || (emoji.FetchDueUtc is null && (emoji.ImageKey is null || tag.Updated >= emoji.UpdatedUtc)))
            {
                emoji.RemoteImageUrl = tag.ImageUrl;
                emoji.FetchDueUtc = now;
                emoji.FetchAttempts = 0;
            }
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another object with the same emoji arrived at the same moment, and its copy won.
            foreach (var entry in db.ChangeTracker.Entries<CustomEmoji>().ToList())
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    /// <summary>
    /// Fetches the images of up to <paramref name="max"/> queued emojis; returns how many were due. A failed fetch is
    /// tried again later, up to <see cref="MaxFetchAttempts"/> times; the emoji keeps any image it already had.
    /// </summary>
    public async Task<int> FetchDueAsync(int max = 10, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await db.CustomEmojis.Where(x => x.FetchDueUtc != null && x.FetchDueUtc <= now).OrderBy(x => x.FetchDueUtc).Take(max).ToListAsync(cancellationToken);
        var images = await Task.WhenAll(due.Select(x => DownloadAsync(x.RemoteImageUrl, cancellationToken)));
        foreach (var (emoji, image) in due.Zip(images))
        {
            if (image is null)
            {
                emoji.FetchAttempts++;
                emoji.FetchDueUtc = emoji.FetchAttempts >= MaxFetchAttempts ? null : DateTimeOffset.UtcNow.AddMinutes(Math.Pow(4, emoji.FetchAttempts - 1));
                await SaveFetchedAsync(emoji, cancellationToken);
                continue;
            }

            emoji.FetchDueUtc = null;
            var previous = Keys(emoji);
            if (await StoreImageAsync(emoji, image, cancellationToken) is { } error)
            {
                logger.LogInformation("Emoji :{Shortcode}: from {Domain} wasn't kept: {Error}", emoji.Shortcode, emoji.Domain, error);
                previous = [];
            }

            var stored = Keys(emoji);
            // A row deleted while its image was fetched (its server was blocked, say) leaves nothing behind.
            await DeleteObjectsAsync(await SaveFetchedAsync(emoji, cancellationToken) ? previous : stored);
        }

        return due.Count;
    }

    private async Task<bool> SaveFetchedAsync(CustomEmoji emoji, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(emoji).State = EntityState.Detached;
            return false;
        }
    }

    // The image's bytes (one more than allowed when it's too big, which StoreImageAsync refuses), or null.
    private async Task<byte[]?> DownloadAsync(string? url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target)
            || !(target.Scheme == Uri.UriSchemeHttps || (options.Value.AllowLocalNetwork && target.Scheme == Uri.UriSchemeHttp)))
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FetchTimeout);
        try
        {
            using var response = await httpClientFactory.CreateClient(FederationNetwork.FetchClient).GetAsync(target, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            return await ReadAsync(stream, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogInformation(ex, "Fetching the emoji image {Url} failed", url);
            return null;
        }
    }

    /// <summary>Forgets the emojis of a blocked server and its subdomains, as Mastodon does.</summary>
    public async Task PurgeDomainAsync(string domain, CancellationToken cancellationToken = default)
    {
        var suffix = "." + domain;
        while (await db.CustomEmojis.Where(x => x.Domain == domain || x.Domain.EndsWith(suffix)).OrderBy(x => x.Id).Take(200).ToListAsync(cancellationToken) is { Count: > 0 } page)
        {
            db.CustomEmojis.RemoveRange(page);
            await db.SaveChangesAsync(cancellationToken);
            await DeleteObjectsAsync(page.SelectMany(Keys));
        }
    }

    // ---- Administration ----

    /// <summary>A page of emojis, this server's or others', and which of their shortcodes this server has too.</summary>
    public async Task<(IReadOnlyList<CustomEmoji> Page, IReadOnlySet<string> LocalCodes, bool HasMore)> ListAsync(bool remote, string? shortcode, string? domain, int page, CancellationToken cancellationToken = default)
    {
        var query = db.CustomEmojis.AsNoTracking().Where(x => remote ? x.Domain != "" : x.Domain == "");
        if (shortcode?.Trim().Trim(':').ToLowerInvariant() is { Length: > 0 } code)
        {
            query = query.Where(x => x.Shortcode.ToLower().Contains(code));
        }

        if (domain?.Trim().ToLowerInvariant() is { Length: > 0 } host)
        {
            query = query.Where(x => x.Domain == host);
        }

        var found = await query
            .OrderBy(x => x.Domain).ThenBy(x => x.Shortcode)
            .Skip((Math.Max(1, page) - 1) * PageSize).Take(PageSize + 1)
            .ToListAsync(cancellationToken);
        var shown = found.Take(PageSize).ToList();
        var codes = shown.Select(x => x.Shortcode).ToList();
        var local = remote
            ? await db.CustomEmojis.Where(x => x.Domain == "" && codes.Contains(x.Shortcode)).Select(x => x.Shortcode).ToListAsync(cancellationToken)
            : codes;
        return (shown, local.ToHashSet(StringComparer.Ordinal), found.Count > PageSize);
    }

    public Task<CustomEmoji?> FindAsync(Guid id, CancellationToken cancellationToken = default)
        => db.CustomEmojis.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    /// <summary>Adds one of this server's own emojis.</summary>
    public async Task<(CustomEmoji? Emoji, string? Error)> CreateAsync(string? shortcode, byte[] image, string? category, bool visibleInPicker, CancellationToken cancellationToken = default)
    {
        var code = shortcode?.Trim().Trim(':') ?? string.Empty;
        if ((ValidateShortcode(code) ?? ValidateCategory(category)) is { } invalid)
        {
            return (null, invalid);
        }

        if (await db.CustomEmojis.AnyAsync(x => x.Domain == "" && x.Shortcode == code, cancellationToken))
        {
            return (null, $"There's already an emoji called :{code}:.");
        }

        return await SaveLocalAsync(new CustomEmoji { Shortcode = code, Category = Clean(category), VisibleInPicker = visibleInPicker }, image, cancellationToken);
    }

    /// <summary>Changes what's given; a blank category clears it. Returns an error, or null.</summary>
    public async Task<string?> UpdateAsync(CustomEmoji emoji, bool? disabled, bool? visibleInPicker, string? category, CancellationToken cancellationToken = default)
    {
        if (ValidateCategory(category) is { } invalid)
        {
            return invalid;
        }

        emoji.Disabled = disabled ?? emoji.Disabled;
        emoji.VisibleInPicker = visibleInPicker ?? emoji.VisibleInPicker;
        emoji.Category = category is null ? emoji.Category : Clean(category);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Copies another server's emoji to this one's set, replacing the image of one with the same shortcode, as Mastodon does.</summary>
    public async Task<(CustomEmoji? Emoji, string? Error)> CopyAsync(CustomEmoji remote, CancellationToken cancellationToken = default)
    {
        if (remote.Domain.Length == 0)
        {
            return (null, "That emoji is already this server's own.");
        }

        if (ValidateShortcode(remote.Shortcode) is { } invalid)
        {
            return (null, invalid);
        }

        using var media = remote.ImageKey is null ? null : await storage.OpenReadAsync(remote.ImageKey, cancellationToken);
        if (media is null)
        {
            return (null, "Its image hasn't been fetched yet.");
        }

        var local = await db.CustomEmojis.FirstOrDefaultAsync(x => x.Domain == "" && x.Shortcode == remote.Shortcode, cancellationToken)
            ?? new CustomEmoji { Shortcode = remote.Shortcode };
        return await SaveLocalAsync(local, await ReadAsync(media.Content, cancellationToken), cancellationToken);
    }

    public async Task DeleteAsync(CustomEmoji emoji, CancellationToken cancellationToken = default)
    {
        db.CustomEmojis.Remove(emoji);
        await db.SaveChangesAsync(cancellationToken);
        await DeleteObjectsAsync(Keys(emoji));
    }

    /// <summary>
    /// Imports a .tar.gz of images named after their shortcodes, as Mastodon's <c>tootctl emoji import</c> does.
    /// Shortcodes already in use, whatever their case, are skipped unless overwriting.
    /// </summary>
    public async Task<EmojiImportResult> ImportAsync(Stream archive, EmojiImportOptions import, CancellationToken cancellationToken = default)
    {
        var (imported, skipped) = (0, 0);
        var failed = new List<string>();
        await using var unzipped = new GZipStream(archive, CompressionMode.Decompress);
        await using var tar = new TarReader(unzipped);
        while (await tar.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
        {
            var file = Path.GetFileName(entry.Name);
            // "._name" files are macOS's own.
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || file.StartsWith("._", StringComparison.Ordinal)
                || Path.GetExtension(file).ToLowerInvariant() is not (".png" or ".gif" or ".webp"))
            {
                continue;
            }

            var code = $"{import.Prefix}{Path.GetFileNameWithoutExtension(file)}{import.Suffix}";
            var lowered = code.ToLowerInvariant();
            var existing = await db.CustomEmojis.FirstOrDefaultAsync(x => x.Domain == "" && x.Shortcode.ToLower() == lowered, cancellationToken);
            if (existing is not null && !import.Overwrite)
            {
                skipped++;
                continue;
            }

            var error = ValidateShortcode(code) ?? ValidateCategory(import.Category);
            if (error is null)
            {
                var emoji = existing ?? new CustomEmoji { Shortcode = code };
                emoji.Category = Clean(import.Category);
                emoji.VisibleInPicker = !import.Unlisted;
                var image = entry.DataStream is null ? [] : await ReadAsync(entry.DataStream, cancellationToken);
                (_, error) = await SaveLocalAsync(emoji, image, cancellationToken);
            }

            if (error is null)
            {
                imported++;
            }
            else
            {
                failed.Add($"{entry.Name}: {error}");
            }
        }

        return new EmojiImportResult(imported, skipped, failed);
    }

    // Stores the image, then the row, then drops the image it replaces.
    private async Task<(CustomEmoji? Emoji, string? Error)> SaveLocalAsync(CustomEmoji emoji, byte[] image, CancellationToken cancellationToken)
    {
        var isNew = db.Entry(emoji).State == EntityState.Detached;
        var previous = Keys(emoji);
        if (await StoreImageAsync(emoji, image, cancellationToken) is { } error)
        {
            if (!isNew)
            {
                await db.Entry(emoji).ReloadAsync(cancellationToken);
            }

            return (null, error);
        }

        if (isNew)
        {
            db.CustomEmojis.Add(emoji);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.Entry(emoji).State = EntityState.Detached;
            await DeleteObjectsAsync(Keys(emoji));
            return (null, $"There's already an emoji called :{emoji.Shortcode}:.");
        }

        await DeleteObjectsAsync(previous);
        return (emoji, null);
    }

    // Checks and stores the image and, for a moving one, a still copy, and points the emoji at them. Returns why it can't.
    private async Task<string?> StoreImageAsync(CustomEmoji emoji, byte[] image, CancellationToken cancellationToken)
    {
        if (image.Length >= MaxImageBytes)
        {
            return $"The image must be smaller than {MaxImageBytes / 1024} KB.";
        }

        // Read from the bytes, whatever the sender claims, so nothing but an image is ever served.
        var type = processor.DetectContentType(new MemoryStream(image, writable: false));
        if (type is null || !ContentTypes.Contains(type))
        {
            return "The image must be a PNG, GIF or WebP.";
        }

        if (processor.ReadDimensions(new MemoryStream(image, writable: false)) is { } size && (long)size.Width * size.Height > MaxPixels)
        {
            return "The image has too many pixels.";
        }

        // libvips reads only the first frame of an animated PNG, so those are told by their animation chunk.
        var moves = processor.IsAnimated(new MemoryStream(image, writable: false)) || (type == "image/png" && image.AsSpan().IndexOf("acTL"u8) >= 0);
        byte[]? still = null;
        if (moves)
        {
            using var turn = await LargeImages.EnterAsync(processor, image, patience: null, cancellationToken);
            still = processor.CreateRendition(image, StaticWidth);
        }

        if (moves && still is null)
        {
            return "The image couldn't be read.";
        }

        var name = $"{Guid.NewGuid():N}.emoji";
        var imageKey = $"{name}{ImageFormats.Extension(type)}";
        await storage.SaveObjectAsync(imageKey, image, type, cancellationToken);
        var staticKey = still is null ? null : $"{name}.static.webp";
        if (staticKey is not null)
        {
            await storage.SaveObjectAsync(staticKey, still!, "image/webp", cancellationToken);
        }

        (emoji.ImageKey, emoji.StaticKey, emoji.ContentType, emoji.UpdatedUtc) = (imageKey, staticKey, type, DateTimeOffset.UtcNow);
        return null;
    }

    /// <summary>Reads an image, stopping at <see cref="MaxImageBytes"/>, which is already too big.</summary>
    public static async Task<byte[]> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var buffer = new byte[MaxImageBytes];
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return buffer[..read];
    }

    private async Task DeleteObjectsAsync(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            try
            {
                await storage.DeleteAsync(key, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not delete the emoji image {Key}", key);
            }
        }
    }

    private static List<string> Keys(CustomEmoji emoji) => [.. new[] { emoji.ImageKey, emoji.StaticKey }.OfType<string>()];

    private static string? Clean(string? category) => string.IsNullOrWhiteSpace(category) ? null : category.Trim();

    private static string? ValidateShortcode(string code)
        => !ShortcodeOnly().IsMatch(code) ? "A shortcode needs at least 2 letters, digits or underscores, and nothing else."
            : code.Length > MaxShortcodeLength ? $"A shortcode can be at most {MaxShortcodeLength} characters."
            : null;

    private static string? ValidateCategory(string? category)
        => category?.Trim().Length > MaxCategoryLength ? $"A category can be at most {MaxCategoryLength} characters." : null;
}

/// <summary>
/// Fetches queued emoji images (see <see cref="CustomEmojis.FetchDueAsync"/>), on one replica at a time. The queue is in
/// the database, so nothing is lost across restarts.
/// </summary>
public sealed class EmojiFetchService(IServiceScopeFactory scopeFactory, IClusterLock clusterLock, ILogger<EmojiFetchService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using var held = await clusterLock.TryAcquireAsync("emoji-fetch", stoppingToken);
                if (held is null)
                {
                    continue;
                }

                using var scope = scopeFactory.CreateScope();
                var emojis = scope.ServiceProvider.GetRequiredService<CustomEmojis>();
                while (await emojis.FetchDueAsync(cancellationToken: stoppingToken) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The database or storage isn't reachable, or similar: try again on the next tick.
                logger.LogError(ex, "Fetching emoji images failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
