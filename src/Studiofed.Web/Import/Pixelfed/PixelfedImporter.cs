using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Import.Pixelfed;

public sealed record PixelfedImportOptions
{
    /// <summary>Pixelfed's APP_URL, such as https://pixelfed.example.</summary>
    public required string AppUrl { get; init; }

    /// <summary>Reads and checks everything, and reports what would happen, without writing or fetching files.</summary>
    public bool DryRun { get; init; }

    /// <summary>
    /// Allows Studiofed to run on another domain than Pixelfed did. Posts move to the new domain's addresses and
    /// follows are left out, since their followers follow the old address.
    /// </summary>
    public bool AllowDomainChange { get; init; }

    /// <summary>Creates each image's smaller copies during the import, rather than on first view.</summary>
    public bool CreateRenditions { get; init; } = true;

    /// <summary>
    /// Copies only the accounts' posts and public collections, into Studiofed accounts that already exist, for
    /// someone moving here from a Pixelfed server that keeps running. The copies are posts of this server, with its
    /// own addresses. The accounts themselves (password, signing key, profile) and everything else (comments,
    /// likes, boosts, follows) stay on Pixelfed, and the Studiofed accounts are left as they are.
    /// </summary>
    public bool PostsOnly { get; init; }

    /// <summary>
    /// With <see cref="PostsOnly"/>, the Studiofed account that takes each Pixelfed account's posts, keyed by the
    /// Pixelfed username. An account not listed goes to the Studiofed account of the same name.
    /// </summary>
    public IReadOnlyDictionary<string, string> Targets { get; init; } = new Dictionary<string, string>();
}

/// <summary>A problem that stops the whole import, such as the domains not matching.</summary>
public sealed class PixelfedImportException(string message) : Exception(message);

/// <summary>What the import did, by category: imported, already there from an earlier run, or skipped with why.</summary>
public sealed class PixelfedImportReport
{
    public SortedDictionary<string, int> Imported { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, int> AlreadyThere { get; } = new(StringComparer.Ordinal);

    /// <summary>Keyed "category: reason".</summary>
    public SortedDictionary<string, int> Skipped { get; } = new(StringComparer.Ordinal);
    public List<string> Warnings { get; } = [];

    /// <summary>Items that failed. Running the import again retries them.</summary>
    public List<string> Errors { get; } = [];

    /// <summary>With posts-only, the Studiofed account each Pixelfed account's posts went to, by Pixelfed username.</summary>
    public SortedDictionary<string, string> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int Count(string category) => Imported.GetValueOrDefault(category);

    internal static void Add(SortedDictionary<string, int> counts, string key, int by = 1)
        => counts[key] = counts.GetValueOrDefault(key) + by;
}

/// <summary>
/// Copies a Pixelfed server's accounts and what they made into Studiofed, so Studiofed can take over Pixelfed's
/// domain. Accounts keep their usernames, signing keys and passwords; posts keep their Pixelfed ids, so other
/// servers' likes, replies, boosts and follows still apply. Nothing is sent to other servers. Running it again
/// adds only what's missing. With <see cref="PixelfedImportOptions.PostsOnly"/> it copies only posts and albums into
/// existing accounts instead, for people moving here from a Pixelfed server that stays up.
/// </summary>
public sealed partial class PixelfedImporter(
    AppDbContext db,
    IMediaStorage storage,
    IImageProcessor processor,
    IImageMetadataReader metadata,
    MediaRenditionService renditions,
    IActivityPubService activityPub,
    PublicUrls urls,
    ILogger<PixelfedImporter> logger)
{
    private const string ImportedReason = "Blocked on Pixelfed (imported)";

    private PixelfedData _data = new();
    private IPixelfedFiles _files = null!;
    private PixelfedImportOptions _options = null!;
    private PixelfedImportReport _report = null!;
    private string _base = string.Empty;
    private string _sourceHost = string.Empty;
    private string _appUrl = string.Empty;
    private bool _sameDomain;
    private HttpRequest _request = null!;
    private Dictionary<long, PfProfile> _profiles = [];
    private Dictionary<string, string> _targets = [];
    private readonly Dictionary<long, LocalUser> _users = [];
    private readonly Dictionary<long, RemoteActor?> _actors = [];
    private readonly Dictionary<long, ImagePost> _posts = [];
    private readonly HashSet<string> _redirects = new(StringComparer.Ordinal);
    private HashSet<string> _blockedDomains = [];
    private HashSet<string> _blockedActors = [];

    public async Task<PixelfedImportReport> RunAsync(PixelfedData data, IPixelfedFiles files, PixelfedImportOptions options, CancellationToken cancellationToken = default)
    {
        _base = urls.BaseUrl
            ?? throw new PixelfedImportException("Set Federation:PublicBaseUrl to the address Studiofed will answer at before importing.");
        if (!Uri.TryCreate(options.AppUrl, UriKind.Absolute, out var source) || (source.Scheme != Uri.UriSchemeHttps && source.Scheme != Uri.UriSchemeHttp))
        {
            throw new PixelfedImportException($"The Pixelfed address must be its APP_URL, such as https://pixelfed.example. Got \"{options.AppUrl}\".");
        }

        var target = new Uri(_base);
        _sameDomain = string.Equals(source.Host, target.Host, StringComparison.OrdinalIgnoreCase);
        if (!_sameDomain && !options.AllowDomainChange && !options.PostsOnly)
        {
            throw new PixelfedImportException(
                $"Pixelfed ran at {source.Host} but Federation:PublicBaseUrl is {_base}. Studiofed has to take over Pixelfed's domain for other " +
                "servers to keep following its accounts. To import onto another domain without followers, pass --allow-domain-change.");
        }

        _data = data;
        _files = files;
        _options = options;
        _report = new PixelfedImportReport();
        _sourceHost = source.Host;
        _appUrl = source.GetLeftPart(UriPartial.Authority);
        _profiles = data.Profiles.GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.First());
        _targets = new Dictionary<string, string>(options.Targets, StringComparer.OrdinalIgnoreCase);
        var context = new DefaultHttpContext();
        context.Request.Scheme = target.Scheme;
        context.Request.Host = new HostString(target.Authority);
        _request = context.Request;

        if (options.PostsOnly)
        {
            await MatchUsersAsync(cancellationToken);
            await ImportPostsAsync(cancellationToken);
            await ImportAlbumsAsync(cancellationToken);
            await SaveAsync(cancellationToken);
            return _report;
        }

        if (!_sameDomain)
        {
            _report.Warnings.Add($"Importing onto {target.Host} rather than {source.Host}: posts move to new addresses and follows aren't imported.");
        }

        await ImportDomainBlocksAsync(cancellationToken);
        await ImportUsersAsync(cancellationToken);
        await ImportPostsAsync(cancellationToken);
        await ImportCommentsAsync(cancellationToken);
        await ImportLikesAsync(cancellationToken);
        await ImportBoostsAsync(cancellationToken);
        await ImportAlbumsAsync(cancellationToken);
        await ImportFollowsAsync(cancellationToken);
        CountUserFilters();
        await SaveAsync(cancellationToken);
        return _report;
    }

    private async Task ImportDomainBlocksAsync(CancellationToken cancellationToken)
    {
        _blockedDomains = (await db.BlockedDomains.Select(x => x.Domain.ToLower()).ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _blockedActors = (await db.BlockedUsers.Where(x => !x.ShadowSilence).Select(x => x.RemoteActorId).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        foreach (var instance in _data.Instances.Where(x => x.Banned))
        {
            var domain = instance.Domain.Trim().ToLowerInvariant();
            if (!_blockedDomains.Add(domain))
            {
                Existing("blocked servers");
                continue;
            }

            Track(new BlockedDomain { Domain = domain, Reason = ImportedReason, Severity = DomainBlockSeverity.Suspend });
            Imported("blocked servers");
        }

        await SaveAsync(cancellationToken);
    }

    private async Task ImportUsersAsync(CancellationToken cancellationToken)
    {
        foreach (var account in _data.Users.OrderBy(x => x.Id))
        {
            if (account.ProfileId is not { } profileId || !_profiles.TryGetValue(profileId, out var profile) || !profile.IsLocal)
            {
                Skip("users", "no profile");
                continue;
            }

            var username = profile.Username.Length > 0 ? profile.Username : account.Username;
            if (!AddressSafe().IsMatch(username))
            {
                Error($"User {username}: the username can't be used in Studiofed's addresses, so the account and what it posted weren't imported.");
                continue;
            }

            var marker = $"/i/web/profile/{profile.Id}";
            var lowered = username.ToLowerInvariant();
            var existing = await db.LocalUsers.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Username.ToLower() == lowered, cancellationToken);
            if (existing is { IsActive: false })
            {
                Error($"User {username}: the Studiofed account with this name is suspended or deleted, so it can't take the import.");
                continue;
            }

            if (existing is not null && await db.LegacyRedirects.AnyAsync(x => x.Path == marker, cancellationToken))
            {
                _users[profile.Id] = existing;
                Existing("users");
                continue;
            }

            if (existing is not null && await db.ImagePosts.AnyAsync(x => x.OwnerId == existing.Id, cancellationToken))
            {
                Error($"User {username}: a Studiofed account with this name already has posts. Remove or rename it, then run the import again.");
                continue;
            }

            if (UsernameRules.Validate(username) is { } rule)
            {
                _report.Warnings.Add($"User {username}: kept as it is, although new Studiofed accounts couldn't use it ({rule}). Its address can't change.");
            }

            var user = existing ?? new LocalUser();
            if (existing is not null)
            {
                _report.Warnings.Add($"User {username}: took over the Studiofed account of that name, which had no posts. Its password, profile and keys are now Pixelfed's.");
            }

            user.Username = username;
            user.DisplayName = Clean(profile.Name) ?? username;
            user.Summary = ActivityPubText.FromHtml(profile.Bio);
            user.AutoApproveFollows = !profile.IsPrivate;
            if (_data.UserSettings.FirstOrDefault(x => x.UserId == account.Id) is { } settings)
            {
                user.ExpandContentWarnings = settings.AlwaysShowCw;
                user.DefaultLicense = PhotoLicenses.FromPixelfedId(DefaultLicenseId(settings.ComposeSettings));
            }

            if (account.IsAdmin)
            {
                user.Role = UserRole.Admin;
            }
            user.CreatedUtc = account.CreatedAt ?? profile.CreatedAt ?? user.CreatedUtc;
            if (!string.IsNullOrWhiteSpace(account.PasswordHash))
            {
                user.PasswordHash = account.PasswordHash;
            }

            await SetEmailAsync(user, account.Email, cancellationToken);
            if (KeyPair(profile.PrivateKey, profile.PublicKey) is { } keys)
            {
                (user.PublicKeyPem, user.PrivateKeyPem) = keys;
            }
            else
            {
                (user.PublicKeyPem, user.PrivateKeyPem) = UserKeys.Generate();
                _report.Warnings.Add($"User {username}: Pixelfed had no usable signing key, so the account has a new one. Other servers fetch it when they next check a signature.");
            }

            if (account.TwoFactorEnabled)
            {
                _report.Warnings.Add($"User {username}: had two-factor sign-in on Pixelfed. That can't be copied, so they sign in with their password alone until they set it up again in Settings.");
            }

            if (existing is null)
            {
                Track(user);
            }

            await ImportAvatarAsync(user, profile, cancellationToken);
            AddRedirect(marker, $"/@{username}");
            await SaveAsync(cancellationToken);
            _users[profile.Id] = user;
            Imported("users");
        }
    }

    // Posts-only: each Pixelfed account's posts go to a Studiofed account that already exists, which is left as it is.
    private async Task MatchUsersAsync(CancellationToken cancellationToken)
    {
        foreach (var account in _data.Users.OrderBy(x => x.Id))
        {
            if (account.ProfileId is not { } profileId || !_profiles.TryGetValue(profileId, out var profile) || !profile.IsLocal)
            {
                Skip("users", "no profile");
                continue;
            }

            var source = profile.Username.Length > 0 ? profile.Username : account.Username;
            var name = _targets.GetValueOrDefault(account.Username) ?? _targets.GetValueOrDefault(source) ?? source;
            var lowered = name.ToLowerInvariant();
            var user = await db.LocalUsers.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Username.ToLower() == lowered, cancellationToken);
            if (user is null)
            {
                Error($"User {source}: Studiofed has no account named {name}. Create it first (sign-up, or Admin → Create user), then run the copy again.");
                continue;
            }

            if (!user.IsActive)
            {
                Error($"User {source}: the Studiofed account {user.Username} is suspended or deleted, so it can't take the posts.");
                continue;
            }

            // Pixelfed only sends a Move to an account that lists the old one as an alias.
            var actor = $"{_appUrl}/users/{source}";
            if (!user.AlsoKnownAs.Contains(actor, StringComparer.OrdinalIgnoreCase))
            {
                _report.Warnings.Add($"User {source}: {user.Username} doesn't list {actor} as an alias yet. Add it in Settings → Moving accounts before starting the move on Pixelfed.");
            }

            _users[profile.Id] = user;
            _report.Accounts[source] = user.Username;
        }
    }

    private async Task SetEmailAsync(LocalUser user, string? email, CancellationToken cancellationToken)
    {
        var normalized = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized) || normalized == user.Email)
        {
            return;
        }

        if (await db.LocalUsers.IgnoreQueryFilters().AnyAsync(x => x.Email == normalized && x.Id != user.Id, cancellationToken))
        {
            _report.Warnings.Add($"User {user.Username}: another Studiofed account already uses their email address, so it wasn't copied.");
            return;
        }

        user.Email = normalized;
    }

    private async Task ImportAvatarAsync(LocalUser user, PfProfile profile, CancellationToken cancellationToken)
    {
        var avatar = _data.Avatars.LastOrDefault(x => x.ProfileId == profile.Id && x.DeletedAt is null && !x.IsRemote);
        if (avatar?.MediaPath is not { Length: > 0 } path || path.Contains("avatars/default", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_options.DryRun)
        {
            Imported("avatars");
            return;
        }

        var bytes = await _files.ReadAsync(new PixelfedFile(path, avatar.CdnUrl), cancellationToken);
        if (bytes is null)
        {
            _report.Warnings.Add($"User {user.Username}: the profile picture couldn't be read, so the account has none.");
            return;
        }

        // Stored as the same pair of squares as an upload; a picture libvips can't read is kept as it is.
        user.IconUrl = await Avatars.CreateAsync(processor, bytes, patience: null, cancellationToken) is { } pictures
            ? await Avatars.SaveAsync(storage, pictures, cancellationToken)
            : (await SaveFileAsync(bytes, path, null, cancellationToken)).Key;
        foreach (var url in new[] { avatar.CdnUrl, StorageUrl(path) })
        {
            AddStorageRedirect(url, MediaUrls.Avatar(user.Username));
        }

        Imported("avatars");
    }

    private async Task ImportPostsAsync(CancellationToken cancellationToken)
    {
        var media = _data.Media
            .Where(x => x.DeletedAt is null && x.StatusId is not null)
            .GroupBy(x => x.StatusId!.Value)
            .ToDictionary(x => x.Key, x => x.OrderBy(m => m.Order).ThenBy(m => m.Id).ToList());
        var tags = _data.Hashtags.GroupBy(x => x.StatusId).ToDictionary(x => x.Key, x => x.Select(t => t.Name).ToList());
        var candidates = _data.Statuses
            .Where(x => _users.ContainsKey(x.ProfileId) && x.InReplyToId is null && x.ReblogOfId is null)
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .ToList();
        var done = 0;

        foreach (var status in candidates)
        {
            done++;
            var owner = _users[status.ProfileId];
            // A copy (posts-only) is a post of this server, remembered by its Pixelfed address; an import keeps that
            // address as its id.
            var importedFrom = _options.PostsOnly ? $"{_appUrl}/p/{_profiles[status.ProfileId].Username}/{status.Id}" : null;
            var legacyUri = _options.PostsOnly ? null : LegacyUri(owner, status.Id);
            var label = importedFrom ?? legacyUri;
            var posts = db.ImagePosts.Include(x => x.Owner);
            var existing = importedFrom is not null
                ? await posts.FirstOrDefaultAsync(x => x.ImportedFrom == importedFrom, cancellationToken)
                : await posts.FirstOrDefaultAsync(x => x.LegacyUri == legacyUri, cancellationToken);
            if (existing is not null)
            {
                _posts[status.Id] = existing;
                Existing("posts");
                continue;
            }

            if (VisibilityOf(status) is not { } visibility)
            {
                Skip("posts", "direct message or draft");
                continue;
            }

            var all = media.GetValueOrDefault(status.Id) ?? [];
            var images = all.Where(IsImage).ToList();
            if (images.Count == 0)
            {
                Skip("posts", all.Count == 0 ? "text only" : "video only");
                continue;
            }

            if (images.Count < all.Count)
            {
                _report.Warnings.Add($"Post {label}: {all.Count - images.Count} video(s) left out. Studiofed posts are photos.");
            }

            var post = new ImagePost
            {
                OwnerId = owner.Id,
                Owner = owner,
                Caption = status.Caption?.Trim() ?? string.Empty,
                Tags = PostTags.Normalize(tags.GetValueOrDefault(status.Id)),
                Visibility = visibility,
                CreatedUtc = status.CreatedAt ?? DateTimeOffset.UtcNow,
                UpdatedUtc = status.EditedAt,
                LegacyUri = legacyUri,
                ImportedFrom = importedFrom
            };
            post.SetSensitivity(status.IsNsfw, WarningOf(status));
            // Pixelfed keeps a licence per image, though its composer sets one for the whole post: take the cover's.
            post.License = PhotoLicenses.FromPixelfedId(images[0].License);

            if (_options.DryRun)
            {
                _posts[status.Id] = post;
                Imported("posts");
                Imported("images", images.Count);
                continue;
            }

            logger.LogInformation("Importing post {Done} of {Total}: {Uri}", done, candidates.Count, label);
            if (await StorePostAsync(post, status, images, cancellationToken))
            {
                _posts[status.Id] = post;
                Imported("posts");
                Imported("images", images.Count);
            }
        }
    }

    // Pixelfed's compose settings are JSON; default_license is a licence id, absent until the user picks one.
    private static long? DefaultLicenseId(string? composeSettings)
    {
        if (string.IsNullOrWhiteSpace(composeSettings))
        {
            return null;
        }

        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(composeSettings);
            return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && json.RootElement.TryGetProperty("default_license", out var id)
                   && id.TryGetInt64(out var value)
                ? value
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // Pixelfed shows (and federates as summary) a status's cw_summary only when the status is marked NSFW.
    private static string? WarningOf(PfStatus status)
        => status.IsNsfw && status.CwSummary?.Trim() is { Length: > 0 } warning
            ? warning.Length <= PostLimits.MaxContentWarningLength ? warning : warning[..PostLimits.MaxContentWarningLength]
            : null;

    // Stores the images and saves the post with its outbox entry and old addresses, or leaves nothing behind.
    private async Task<bool> StorePostAsync(ImagePost post, PfStatus status, List<PfMedia> images, CancellationToken cancellationToken)
    {
        var stored = new List<string>();
        var added = new List<object>();
        var damaged = new List<string?>();
        try
        {
            for (var position = 0; position < images.Count; position++)
            {
                var source = images[position];
                var bytes = await _files.ReadAsync(new PixelfedFile(source.MediaPath, source.CdnUrl), cancellationToken)
                    ?? throw new InvalidOperationException($"image {source.Id} ({source.MediaPath}) couldn't be read");
                var (key, contentType) = await SaveFileAsync(bytes, source.MediaPath, source.Mime, cancellationToken);
                stored.Add(key);
                var size = processor.ReadDimensions(new MemoryStream(bytes, writable: false));
                string? blurHash;
                using (await LargeImages.EnterAsync(processor, bytes, patience: null, cancellationToken))
                {
                    blurHash = processor.ComputeBlurHash(new MemoryStream(bytes, writable: false));
                }

                if (blurHash is null)
                {
                    damaged.Add(source.MediaPath);
                }

                post.Media.Add(new PostMedia
                {
                    PostId = post.Id,
                    Position = position,
                    ObjectKey = key,
                    ContentType = contentType,
                    Width = size?.Width ?? source.Width,
                    Height = size?.Height ?? source.Height,
                    // Pixelfed's own, which other servers already have; computed when it had none.
                    BlurHash = Clean(source.Blurhash) ?? blurHash,
                    AltText = Clean(source.Caption),
                    Animated = processor.IsAnimated(new MemoryStream(bytes, writable: false)),
                    Exif = metadata.Read(new MemoryStream(bytes, writable: false))
                });
            }

            db.ImagePosts.Add(post);
            added.Add(post);
            added.AddRange(post.Media);
            if (post.Visibility.IsLinkReadable())
            {
                // The outbox lists a post's Create, as for posts made here.
                var entry = new FederatedActivity
                {
                    ActivityId = $"{post.Id}:create",
                    Username = post.Owner!.Username,
                    Type = "Create",
                    PayloadJson = JsonSerializer.Serialize(activityPub.BuildCreateActivity(_request, post)),
                    Direction = ActivityDirection.Outbound,
                    CreatedUtc = post.CreatedUtc
                };
                db.FederatedActivities.Add(entry);
                added.Add(entry);
            }

            added.AddRange(AddRedirect($"/i/web/post/{status.Id}", $"/photo/{post.Id}"));
            for (var i = 0; i < images.Count; i++)
            {
                var location = MediaUrls.PostMedia(post.Id, post.Media[i].Id);
                foreach (var url in new[] { images[i].CdnUrl, images[i].ThumbnailUrl, StorageUrl(images[i].MediaPath), StorageUrl(images[i].ThumbnailPath) })
                {
                    added.AddRange(AddStorageRedirect(url, location));
                }
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Error($"Post {post.LegacyUri ?? post.ImportedFrom}: {ex.Message}. Not imported; run the import again to retry it.");
            foreach (var entity in added)
            {
                db.Entry(entity).State = EntityState.Detached;
            }

            foreach (var redirect in added.OfType<LegacyRedirect>())
            {
                _redirects.Remove(redirect.Path);
            }

            foreach (var key in stored)
            {
                await DeleteQuietlyAsync(key);
            }

            return false;
        }

        foreach (var path in damaged)
        {
            _report.Warnings.Add($"Post {post.LegacyUri ?? post.ImportedFrom}: image {path} can't be decoded, so it won't show while its owner's watermark is on.");
        }

        if (_options.CreateRenditions)
        {
            var watermark = Watermarks.For(post, _request);
            foreach (var image in post.Media)
            {
                try
                {
                    await renditions.CreateAllAsync(image.ObjectKey, watermark, image.Animated, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // They're made on first view instead.
                    logger.LogWarning(ex, "Could not create the smaller copies of {Key}", image.ObjectKey);
                }
            }
        }

        return true;
    }

    private async Task ImportCommentsAsync(CancellationToken cancellationToken)
    {
        var statuses = _data.Statuses.ToDictionary(x => x.Id);
        foreach (var status in _data.Statuses.Where(x => x.InReplyToId is not null && x.ReblogOfId is null).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id))
        {
            if (!_posts.TryGetValue(status.InReplyToId!.Value, out var post))
            {
                Skip("comments", statuses.TryGetValue(status.InReplyToId.Value, out var parent) && parent.InReplyToId is not null
                    ? "reply to a comment"
                    : "reply to a post that wasn't imported");
                continue;
            }

            var visibility = (status.Visibility ?? status.Scope)?.ToLowerInvariant();
            if (visibility is not ("public" or "unlisted") && !(visibility == "private" && post.Visibility == PostVisibility.FollowersOnly))
            {
                Skip("comments", "not public");
                continue;
            }

            var comment = new Comment
            {
                PostId = post.Id,
                ContentWarning = WarningOf(status),
                CreatedUtc = status.CreatedAt ?? DateTimeOffset.UtcNow,
                UpdatedUtc = status.EditedAt
            };
            if (_users.TryGetValue(status.ProfileId, out var author))
            {
                comment.LocalUserId = author.Id;
                comment.Uri = LegacyUri(author, status.Id);
                comment.Content = Truncate(status.Caption?.Trim() is { Length: > 0 } caption ? caption : ActivityPubText.FromHtml(status.Rendered));
            }
            else
            {
                if (await ActorAsync(status.ProfileId, "comments", cancellationToken) is not { } actor)
                {
                    continue;
                }

                if ((HttpUrl(status.Uri) ?? HttpUrl(status.ObjectUrl)) is not { } uri)
                {
                    Skip("comments", "no ActivityPub id");
                    continue;
                }

                comment.RemoteActorId = actor.Uri;
                comment.Uri = uri;
                comment.Url = HttpUrl(status.Url);
                comment.Content = Truncate(status.Rendered is { Length: > 0 } html ? ActivityPubText.FromHtml(html) : status.Caption?.Trim() ?? string.Empty);
            }

            if (comment.Content.Length == 0)
            {
                Skip("comments", "empty");
                continue;
            }

            if (await db.Comments.AnyAsync(x => x.Uri == comment.Uri, cancellationToken))
            {
                Existing("comments");
                continue;
            }

            Track(comment);
            AddRedirect($"/i/web/post/{status.Id}", $"/photo/{post.Id}");
            Imported("comments");
        }

        await SaveAsync(cancellationToken);
    }

    private async Task ImportLikesAsync(CancellationToken cancellationToken)
    {
        var seen = new HashSet<(Guid, string)>();
        foreach (var like in _data.Likes.Where(x => x.DeletedAt is null).OrderBy(x => x.Id))
        {
            if (like.IsComment)
            {
                Skip("likes", "like of a comment");
                continue;
            }

            if (!_posts.TryGetValue(like.StatusId, out var post))
            {
                Skip("likes", _users.ContainsKey(like.ProfileId) ? "like of a post from another server" : "like of a post that wasn't imported");
                continue;
            }

            var entity = new LikeActivity { PostId = post.Id, CreatedUtc = like.CreatedAt ?? DateTimeOffset.UtcNow };
            if (_users.TryGetValue(like.ProfileId, out var liker))
            {
                if (!seen.Add((post.Id, liker.Id.ToString()))
                    || await db.LikeActivities.AnyAsync(x => x.PostId == post.Id && x.LocalUserId == liker.Id, cancellationToken))
                {
                    Existing("likes");
                    continue;
                }

                entity.LocalUserId = liker.Id;
                entity.ActivityId = $"local-like:{Guid.NewGuid():N}";
            }
            else
            {
                if (post.Visibility == PostVisibility.Private || await ActorAsync(like.ProfileId, "likes", cancellationToken) is not { } actor)
                {
                    continue;
                }

                if (!seen.Add((post.Id, actor.Uri))
                    || await db.LikeActivities.AnyAsync(x => x.PostId == post.Id && x.RemoteActorId == actor.Uri, cancellationToken))
                {
                    Existing("likes");
                    continue;
                }

                // Pixelfed doesn't keep the Like's own id; an Undo is matched by who liked what instead.
                entity.RemoteActorId = actor.Uri;
                entity.ActivityId = $"{actor.Uri}#likes/pixelfed-{like.Id}";
            }

            Track(entity);
            Imported("likes");
        }

        await SaveAsync(cancellationToken);
    }

    private async Task ImportBoostsAsync(CancellationToken cancellationToken)
    {
        var seen = new HashSet<(Guid, string)>();
        foreach (var status in _data.Statuses.Where(x => x.ReblogOfId is not null).OrderBy(x => x.Id))
        {
            if (!_posts.TryGetValue(status.ReblogOfId!.Value, out var post) || !post.Visibility.IsLinkReadable())
            {
                Skip("boosts", "boost of a post that wasn't imported");
                continue;
            }

            if (_users.TryGetValue(status.ProfileId, out var booster))
            {
                // The id Pixelfed sent its Announce with, so undoing the boost later names the one other servers have.
                var sentId = $"{LegacyUri(booster, status.Id)}/activity";
                if (!seen.Add((post.Id, booster.Id.ToString()))
                    || await db.AnnounceActivities.AnyAsync(x => x.ActivityId == sentId || (x.PostId == post.Id && x.LocalUserId == booster.Id), cancellationToken))
                {
                    Existing("boosts");
                    continue;
                }

                Track(new AnnounceActivity { PostId = post.Id, LocalUserId = booster.Id, ActivityId = sentId, CreatedUtc = status.CreatedAt ?? DateTimeOffset.UtcNow });
                Imported("boosts");
                continue;
            }

            if (await ActorAsync(status.ProfileId, "boosts", cancellationToken) is not { } actor)
            {
                continue;
            }

            var activityId = HttpUrl(status.Uri) ?? HttpUrl(status.ObjectUrl) ?? $"{actor.Uri}#announces/pixelfed-{status.Id}";
            if (!seen.Add((post.Id, actor.Uri))
                || await db.AnnounceActivities.AnyAsync(x => x.ActivityId == activityId || (x.PostId == post.Id && x.RemoteActorId == actor.Uri), cancellationToken))
            {
                Existing("boosts");
                continue;
            }

            Track(new AnnounceActivity { PostId = post.Id, RemoteActorId = actor.Uri, ActivityId = activityId, CreatedUtc = status.CreatedAt ?? DateTimeOffset.UtcNow });
            Imported("boosts");
        }

        await SaveAsync(cancellationToken);
    }

    // Public collections become hand-filled albums, holding the posts that were imported, in Pixelfed's order.
    // Private and draft ones are left out: Studiofed's albums are shown to everyone who can see their posts.
    private async Task ImportAlbumsAsync(CancellationToken cancellationToken)
    {
        foreach (var collection in _data.Collections.OrderBy(x => x.Id))
        {
            if (!_users.TryGetValue(collection.ProfileId, out var owner))
            {
                Skip("albums", "collection of an account that wasn't imported");
                continue;
            }

            if (!string.Equals(collection.Visibility, "public", StringComparison.OrdinalIgnoreCase))
            {
                Skip("albums", "private or draft collection");
                continue;
            }

            var marker = $"/c/{collection.Id}";
            var importedFrom = _options.PostsOnly ? $"{_appUrl}{marker}" : null;
            if (importedFrom is not null
                    ? await db.Albums.AnyAsync(x => x.ImportedFrom == importedFrom, cancellationToken)
                    : _redirects.Contains(marker) || await db.LegacyRedirects.AnyAsync(x => x.Path == marker, cancellationToken))
            {
                Existing("albums");
                continue;
            }

            var title = (collection.Title ?? string.Empty).Trim();
            var album = new Album
            {
                OwnerId = owner.Id,
                Title = title.Length == 0 ? "Untitled" : title[..Math.Min(title.Length, AlbumLimits.MaxTitleLength)],
                Description = Truncate((collection.Description ?? string.Empty).Trim(), AlbumLimits.MaxDescriptionLength),
                Kind = AlbumKind.Manual,
                CreatedUtc = collection.CreatedAt ?? DateTimeOffset.UtcNow,
                UpdatedUtc = collection.CreatedAt ?? DateTimeOffset.UtcNow,
                ImportedFrom = importedFrom
            };

            var position = 0;
            foreach (var item in _data.CollectionItems.Where(x => x.CollectionId == collection.Id).OrderBy(x => x.Order))
            {
                if (item.ObjectType?.EndsWith("Status", StringComparison.Ordinal) == true && _posts.TryGetValue(item.ObjectId, out var post) && post.OwnerId == owner.Id)
                {
                    album.Items.Add(new AlbumItem { PostId = post.Id, Position = position++ });
                }
                else
                {
                    Skip("album posts", "post that wasn't imported");
                }
            }

            Track(album);
            AddRedirect(marker, $"/@{owner.Username}/albums/{album.Id}");
            Imported("albums");
        }

        await SaveAsync(cancellationToken);
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    private async Task ImportFollowsAsync(CancellationToken cancellationToken)
    {
        var pending = _data.FollowRequests.Where(x => !x.IsRejected).ToList();
        if (!_sameDomain)
        {
            var count = _data.Followers.Count + pending.Count;
            if (count > 0)
            {
                Skip("follows", "the domain changed, and they follow the old address", count);
            }

            return;
        }

        foreach (var follow in _data.Followers.OrderBy(x => x.Id))
        {
            await ImportFollowAsync(follow.Id, follow.ProfileId, follow.FollowingId, accepted: true, followId: null, follow.CreatedAt, cancellationToken);
        }

        foreach (var request in pending.OrderBy(x => x.Id))
        {
            await ImportFollowAsync(request.Id, request.FollowerId, request.FollowingId, accepted: false, FollowIdOf(request.Activity), request.CreatedAt, cancellationToken);
        }

        await SaveAsync(cancellationToken);
    }

    private async Task ImportFollowAsync(long id, long followerId, long followingId, bool accepted, string? followId, DateTimeOffset? createdAt, CancellationToken cancellationToken)
    {
        var created = createdAt ?? DateTimeOffset.UtcNow;
        var followerHere = _users.TryGetValue(followerId, out var follower);
        if (_users.TryGetValue(followingId, out var target))
        {
            string actorUri;
            string inbox;
            string category;
            if (followerHere)
            {
                actorUri = ActorUrl(follower!);
                inbox = string.Empty;
                category = "follows between accounts here";
                followId = $"local-follow:{Guid.NewGuid():N}";
            }
            else
            {
                category = accepted ? "followers" : "follow requests";
                if (await ActorAsync(followerId, category, cancellationToken) is not { } actor)
                {
                    return;
                }

                inbox = actor.Inbox.Length > 0 ? actor.Inbox : actor.SharedInbox ?? string.Empty;
                if (inbox.Length == 0)
                {
                    Skip(category, "no inbox to deliver to");
                    return;
                }

                actorUri = actor.Uri;
                followId ??= $"{actor.Uri}#follows/pixelfed-{id}";
            }

            if (await db.FollowRequests.AnyAsync(x => x.LocalUserId == target.Id && x.RemoteActorId == actorUri, cancellationToken)
                || db.ChangeTracker.Entries<FollowRequest>().Any(x => x.Entity.LocalUserId == target.Id && x.Entity.RemoteActorId == actorUri))
            {
                Existing(category);
                return;
            }

            Track(new FollowRequest
            {
                LocalUserId = target.Id,
                FollowerUserId = followerHere ? follower!.Id : null,
                RemoteActorId = actorUri,
                RemoteInbox = inbox,
                ActivityId = followId,
                Approved = accepted,
                CreatedUtc = created,
                ApprovedUtc = accepted ? created : null
            });
            Imported(category);
            return;
        }

        if (!followerHere)
        {
            Skip("follows", "neither account was imported");
            return;
        }

        var following = accepted ? "following" : "follow requests sent";
        if (await ActorAsync(followingId, following, cancellationToken) is not { } followed)
        {
            return;
        }

        if (await db.RemoteFollows.AnyAsync(x => x.LocalUserId == follower!.Id && x.RemoteActorId == followed.Id, cancellationToken)
            || db.ChangeTracker.Entries<RemoteFollow>().Any(x => x.Entity.LocalUserId == follower!.Id && x.Entity.RemoteActorId == followed.Id))
        {
            Existing(following);
            return;
        }

        // Their server answers or undoes the original Follow, whose id Pixelfed didn't keep; answers are also
        // matched by who sent them.
        Track(new RemoteFollow
        {
            LocalUserId = follower!.Id,
            RemoteActorId = followed.Id,
            RemoteActor = followed,
            FollowActivityId = $"{ActorUrl(follower)}{RemoteFollow.ImportedId}{id}",
            State = accepted ? RemoteFollowState.Accepted : RemoteFollowState.Pending,
            CreatedUtc = created,
            AcceptedUtc = accepted ? created : null
        });
        Imported(following);
    }

    private void CountUserFilters()
    {
        var count = _data.UserFilters.Count(x => _users.ContainsKey(x.ProfileId));
        if (count > 0)
        {
            Skip("account blocks and mutes", "Studiofed's blocks apply to the whole server: add the ones you want in Admin", count);
        }
    }

    /// <summary>
    /// The stored account for a remote Pixelfed profile, added from what Pixelfed knew of it if Studiofed doesn't
    /// have it. Null, with the reason counted under <paramref name="category"/>, for deleted, unknown or blocked accounts.
    /// </summary>
    private async Task<RemoteActor?> ActorAsync(long profileId, string category, CancellationToken cancellationToken)
    {
        if (_actors.TryGetValue(profileId, out var known))
        {
            if (known is null)
            {
                Skip(category, "account deleted, unknown or blocked");
            }

            return known;
        }

        var actor = await ResolveActorAsync(profileId, cancellationToken);
        _actors[profileId] = actor;
        if (actor is null)
        {
            Skip(category, "account deleted, unknown or blocked");
        }

        return actor;
    }

    private async Task<RemoteActor?> ResolveActorAsync(long profileId, CancellationToken cancellationToken)
    {
        if (!_profiles.TryGetValue(profileId, out var profile) || profile.IsLocal || profile.DeletedAt is not null
            || HttpUrl(profile.RemoteUrl) is not { } uri
            || InboundChecks.DomainOf(uri) is not { } domain
            || _blockedDomains.Contains(domain)
            || _blockedActors.Contains(uri))
        {
            return null;
        }

        var stored = await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == uri, cancellationToken);
        if (stored is not null)
        {
            return stored;
        }

        // Pixelfed names remote accounts @user@domain.
        var name = profile.Username.TrimStart('@').Split('@')[0];
        if (name.Length == 0)
        {
            name = new Uri(uri).Segments.LastOrDefault()?.Trim('/') ?? domain;
        }

        var avatar = _data.Avatars.LastOrDefault(x => x.ProfileId == profileId && x.DeletedAt is null);
        var actor = new RemoteActor
        {
            Uri = uri,
            Username = name,
            Domain = profile.Domain ?? domain,
            DisplayName = Clean(profile.Name) ?? name,
            Summary = ActivityPubText.FromHtml(profile.Bio),
            AvatarUrl = HttpUrl(avatar?.RemoteUrl) ?? HttpUrl(profile.AvatarUrl),
            Inbox = HttpUrl(profile.InboxUrl) ?? string.Empty,
            SharedInbox = HttpUrl(profile.SharedInbox),
            FollowersUrl = HttpUrl(profile.FollowersUrl),
            OutboxUrl = HttpUrl(profile.OutboxUrl),
            PublicKeyId = profile.KeyId,
            PublicKeyPem = profile.PublicKey,
            ManuallyApprovesFollowers = profile.IsPrivate,
            // When Pixelfed last fetched them, so Studiofed refreshes them as it would its own stale copies.
            FetchedUtc = profile.LastFetchedAt ?? profile.UpdatedAt ?? profile.CreatedAt ?? DateTimeOffset.UtcNow
        };
        Track(actor);
        Imported("remote accounts");
        return actor;
    }

    private async Task<(string Key, string ContentType)> SaveFileAsync(byte[] bytes, string? path, string? mime, CancellationToken cancellationToken)
    {
        var (contentType, extension) = Sniff(bytes, path, mime);
        var file = new FormFile(new MemoryStream(bytes, writable: false), 0, bytes.Length, "file", $"import{extension}")
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
        return (await storage.SaveAsync(file, cancellationToken), contentType);
    }

    // The type from the file's own bytes; Pixelfed records JPEGs as image/jpg, which browsers won't show inline.
    public static (string ContentType, string Extension) Sniff(byte[] bytes, string? path, string? mime)
    {
        ReadOnlySpan<byte> b = bytes;
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
        {
            return ("image/jpeg", ".jpg");
        }

        if (b.Length >= 8 && b[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return ("image/png", ".png");
        }

        if (b.Length >= 6 && (b[..6].SequenceEqual("GIF87a"u8) || b[..6].SequenceEqual("GIF89a"u8)))
        {
            return ("image/gif", ".gif");
        }

        if (b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8))
        {
            return ("image/webp", ".webp");
        }

        if (b.Length >= 12 && b[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = System.Text.Encoding.ASCII.GetString(b[8..12]);
            if (brand is "avif" or "avis")
            {
                return ("image/avif", ".avif");
            }

            if (brand is "heic" or "heix" or "mif1" or "msf1" or "heim" or "heis")
            {
                return ("image/heic", ".heic");
            }
        }

        var type = mime?.Trim().ToLowerInvariant() switch
        {
            null or "" => "application/octet-stream",
            "image/jpg" => "image/jpeg",
            var other => other
        };
        var extension = Path.GetExtension(path ?? string.Empty);
        return (type, string.IsNullOrEmpty(extension) ? ".bin" : extension.ToLowerInvariant());
    }

    // The public key as Pixelfed published it is what other servers cached; the private key must match it.
    public static (string PublicKeyPem, string PrivateKeyPem)? KeyPair(string? privateKeyPem, string? publicKeyPem)
    {
        if (string.IsNullOrWhiteSpace(privateKeyPem))
        {
            return null;
        }

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(privateKeyPem.Replace("\\n", "\n"));
            if (!string.IsNullOrWhiteSpace(publicKeyPem))
            {
                using var published = RSA.Create();
                published.ImportFromPem(publicKeyPem.Replace("\\n", "\n"));
                if (!published.ExportParameters(false).Modulus!.AsSpan().SequenceEqual(rsa.ExportParameters(false).Modulus))
                {
                    return null;
                }
            }

            return (rsa.ExportSubjectPublicKeyInfoPem(), rsa.ExportPkcs8PrivateKeyPem());
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    private static string? FollowIdOf(string? activityJson)
    {
        if (string.IsNullOrWhiteSpace(activityJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(activityJson);
            return HttpUrl(InboundChecks.Text(document.RootElement, "id"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PostVisibility? VisibilityOf(PfStatus status) => (status.Visibility ?? status.Scope)?.ToLowerInvariant() switch
    {
        "public" => PostVisibility.Public,
        "unlisted" => PostVisibility.Unlisted,
        "private" => PostVisibility.FollowersOnly,
        _ => null
    };

    private static bool IsImage(PfMedia media) => media.Mime?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;

    private string LegacyUri(LocalUser user, long statusId) => $"{_base}/p/{user.Username}/{statusId}";

    private string ActorUrl(LocalUser user) => $"{_base}/users/{user.Username}";

    // Pixelfed serves storage/app/public at /storage/ when it keeps files on disk.
    private string? StorageUrl(string? path)
        => path is { Length: > 0 } && path.StartsWith("public/", StringComparison.Ordinal) ? $"{_appUrl}/storage/{path["public/".Length..]}" : null;

    private IEnumerable<LegacyRedirect> AddStorageRedirect(string? url, string location)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && string.Equals(uri.Host, _sourceHost, StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith("/storage/", StringComparison.Ordinal))
        {
            return AddRedirect(uri.AbsolutePath, location);
        }

        return [];
    }

    // Returns the redirect it added, if any, so a failed post can take it back. A posts-only copy adds none:
    // Pixelfed keeps its own addresses.
    private IEnumerable<LegacyRedirect> AddRedirect(string path, string location)
    {
        if (_options.PostsOnly || path.Length > 1024 || !_redirects.Add(path) || db.LegacyRedirects.AsNoTracking().Any(x => x.Path == path))
        {
            return [];
        }

        var redirect = new LegacyRedirect { Path = path, Location = location };
        Track(redirect);
        return [redirect];
    }

    private void Track(object entity)
    {
        if (!_options.DryRun)
        {
            db.Add(entity);
        }
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (!_options.DryRun)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task DeleteQuietlyAsync(string key)
    {
        try
        {
            await storage.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete {Key}", key);
        }
    }

    private void Imported(string category, int by = 1) => PixelfedImportReport.Add(_report.Imported, category, by);

    private void Existing(string category) => PixelfedImportReport.Add(_report.AlreadyThere, category);

    private void Skip(string category, string reason, int by = 1) => PixelfedImportReport.Add(_report.Skipped, $"{category}: {reason}", by);

    private void Error(string message)
    {
        _report.Errors.Add(message);
        logger.LogError("{Message}", message);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Truncate(string value) => value.Length <= PostLimits.RemoteCommentLength ? value : value[..PostLimits.RemoteCommentLength];

    private static string? HttpUrl(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && value!.Length <= 2048
            ? value
            : null;

    // Pixelfed allows letters, digits and one of - . _; Studiofed's addresses carry them unescaped.
    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")]
    private static partial Regex AddressSafe();
}
