using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>
/// The server described as Mastodon's <c>GET /api/v1/instance</c> and <c>GET /api/v2/instance</c> describe one, for
/// directories, crawlers and apps. Studiofed offers the part of Mastodon's client API that apps such as Elk need
/// (see the Mastodon*Controller classes), so, as Pixelfed does, the version claims Mastodon 3.5.3 compatibility, and
/// what Studiofed has no counterpart for (streaming, push, polls, video, translation) is reported as off or zero.
/// </summary>
public sealed class MastodonInstance(
    AppDbContext db,
    Branding branding,
    Policies policies,
    IInstanceStatsRepository stats,
    IPublicProfiles profiles,
    IFollows follows,
    PublicUrls urls,
    IConfiguration configuration,
    IOptions<RegistrationOptions> registration,
    IOptions<PostOptions> posts)
{
    /// <summary>The Mastodon version Studiofed claims to be compatible with, as Pixelfed does.</summary>
    public const string CompatibleMastodonVersion = "3.5.3";

    /// <summary>The icon shown when the server has no logo, served by the web app (180 by 180 pixels).</summary>
    public const string DefaultIconPath = "/apple-touch-icon.png";

    public async Task<object> V2Async(HttpRequest request, CancellationToken cancellationToken = default)
    {
        var site = await SiteAsync(request, cancellationToken);
        var (users, _, _) = await stats.GetStatsAsync(cancellationToken);
        var terms = await policies.GetPageAsync("terms-of-service", site.Domain, cancellationToken);
        var options = registration.Value;

        return new
        {
            domain = site.Domain,
            title = site.Branding.Name,
            version = site.Version,
            source_url = InstanceController.SourceUrl,
            description = site.Branding.IntroText ?? string.Empty,
            usage = new { users = new { active_month = users } },
            thumbnail = new { url = site.Thumbnail, description = string.Empty },
            icon = new[] { new { src = urls.Absolute(request, DefaultIconPath), size = "180x180" } },
            languages = Languages,
            configuration = new
            {
                urls = new
                {
                    streaming = Streaming(request),
                    status = (string?)null,
                    about = urls.Absolute(request, "/about"),
                    privacy_policy = urls.Absolute(request, "/privacy-policy"),
                    terms_of_service = terms.Published ? urls.Absolute(request, "/terms-of-service") : null
                },
                vapid = new { public_key = string.Empty },
                accounts = new { max_featured_tags = 0, max_pinned_statuses = 0 },
                statuses = Statuses,
                media_attachments = new
                {
                    supported_mime_types = ImageFormats.Web.Order().ToArray(),
                    description_limit = PostLimits.MaxAltTextLength,
                    image_size_limit = posts.Value.MaxFileBytes,
                    image_matrix_limit = posts.Value.MaxPixels,
                    video_size_limit = 0,
                    video_frame_rate_limit = 0,
                    video_matrix_limit = 0
                },
                polls = Polls,
                translation = new { enabled = false },
                limited_federation = false
            },
            registrations = new
            {
                enabled = options.Mode != RegistrationMode.Closed,
                approval_required = options.Mode == RegistrationMode.Approval,
                message = options.Mode == RegistrationMode.Closed && options.ClosedMessage.Trim().Length > 0
                    ? ActivityPubText.ToHtml(options.ClosedMessage)
                    : null,
                url = (string?)null,
                min_age = (int?)null,
                reason_required = options.Mode == RegistrationMode.Approval && options.RequireReason
            },
            api_versions = new { mastodon = 0 },
            contact = new { email = site.Branding.ContactEmail ?? string.Empty, account = site.Contact },
            rules = site.Rules
        };
    }

    public async Task<object> V1Async(HttpRequest request, CancellationToken cancellationToken = default)
    {
        var site = await SiteAsync(request, cancellationToken);
        var (users, statuses, _) = await stats.GetStatsAsync(cancellationToken);
        var domains = await db.RemoteActors.AsNoTracking().Select(x => x.Domain).Distinct().CountAsync(cancellationToken);
        var options = registration.Value;

        return new
        {
            uri = site.Domain,
            title = site.Branding.Name,
            short_description = site.Branding.IntroText ?? string.Empty,
            description = ActivityPubText.ToHtml(site.Branding.IntroText),
            email = site.Branding.ContactEmail ?? string.Empty,
            version = site.Version,
            urls = new { streaming_api = Streaming(request) },
            stats = new { user_count = users, status_count = statuses, domain_count = domains },
            thumbnail = site.Thumbnail,
            languages = Languages,
            registrations = options.Mode != RegistrationMode.Closed,
            approval_required = options.Mode == RegistrationMode.Approval,
            invites_enabled = options.Invites != InvitePolicy.Off,
            configuration = new
            {
                accounts = new { max_featured_tags = 0 },
                statuses = Statuses,
                media_attachments = new
                {
                    supported_mime_types = ImageFormats.Web.Order().ToArray(),
                    image_size_limit = posts.Value.MaxFileBytes,
                    image_matrix_limit = posts.Value.MaxPixels,
                    video_size_limit = 0,
                    video_frame_rate_limit = 0,
                    video_matrix_limit = 0
                },
                polls = Polls
            },
            contact_account = site.Contact,
            rules = site.Rules
        };
    }

    // Studiofed's own pages are in English only.
    private static readonly string[] Languages = ["en"];

    // Studiofed counts every character of a link, so no length is reserved for one.
    private object Statuses => new
    {
        max_characters = PostLimits.MaxCaptionLength,
        max_media_attachments = posts.Value.MaxImagesPerPost,
        characters_reserved_per_url = 0
    };

    private static readonly object Polls = new { max_options = 0, max_characters_per_option = 0, min_expiration = 0, max_expiration = 0 };

    private sealed record Site(string Domain, string Version, BrandingView Branding, string Thumbnail, object? Contact, object[] Rules);

    private async Task<Site> SiteAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var current = await branding.GetAsync(cancellationToken);
        var domain = urls.HandleDomain(request);
        var thumbnail = urls.Absolute(request, current.LogoUrl ?? DefaultIconPath);
        var rules = (await policies.ListRulesAsync(cancellationToken))
            .Select(x => (object)new { id = x.Id.ToString(), text = x.Text, hint = x.Hint ?? string.Empty })
            .ToArray();
        var contact = current.ContactUsername is { } username ? await AccountAsync(request, username, thumbnail, cancellationToken) : null;
        var version = $"{CompatibleMastodonVersion} (compatible; Studiofed {InstanceController.SoftwareVersionFrom(configuration)})";
        return new Site(domain, version, current, thumbnail, contact, rules);
    }

    /// <summary>
    /// The contact as Mastodon's Account entity, or null when the account is gone (suspended, deleted or renamed).
    /// Without an avatar or header, the server's logo stands in, as Mastodon gives a placeholder image.
    /// </summary>
    private async Task<object?> AccountAsync(HttpRequest request, string username, string placeholder, CancellationToken cancellationToken)
    {
        var user = await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(x => x.Username == username, cancellationToken);
        var profile = user is null ? null : await profiles.FindAsync(user.Username, PostAudience.Anyone, cancellationToken);
        if (user is null || profile is null)
        {
            return null;
        }

        var lastPost = await db.ImagePosts.AsNoTracking()
            .Where(x => x.OwnerId == user.Id)
            .ListedFor(PostAudience.Anyone)
            .MaxAsync(x => (DateTimeOffset?)x.CreatedUtc, cancellationToken);
        await CustomEmojis.AttachAsync(db, [user], cancellationToken);
        var avatar = profile.AvatarUrl is { } avatarUrl ? Absolute(request, avatarUrl) : placeholder;
        var header = MediaUrls.ResolveHeaderUrl(user.Username, user.ImageUrl) is { } headerUrl ? Absolute(request, headerUrl) : placeholder;
        var profileUrl = urls.Absolute(request, $"/@{user.Username}");

        return new
        {
            id = user.Id.ToString(),
            username = user.Username,
            acct = user.Username,
            url = profileUrl,
            uri = urls.Absolute(request, $"/users/{user.Username}"),
            display_name = profile.DisplayName,
            note = ActivityPubText.ToHtml(profile.Summary, mentions: user.SummaryMentions),
            avatar,
            avatar_static = avatar,
            header,
            header_static = header,
            locked = profile.ManuallyApprovesFollowers,
            fields = Array.Empty<object>(),
            emojis = user.Emojis.Select(x => CustomEmojis.ToMastodon(urls, request, x)).ToArray(),
            bot = false,
            group = false,
            discoverable = (bool?)null,
            indexable = false,
            hide_collections = false,
            // As Mastodon: the day the account was made, at midnight UTC, and the day of its last public post.
            created_at = profile.CreatedUtc.UtcDateTime.Date.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            last_status_at = lastPost?.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            statuses_count = profile.Posts,
            followers_count = profile.Followers,
            following_count = await follows.CountFollowingAsync(user.Id, cancellationToken),
            roles = Array.Empty<object>()
        };
    }

    // Mastodon's streaming address is required; Studiofed has no streaming, so this names the server itself.
    private string Streaming(HttpRequest request)
    {
        var site = new Uri(urls.Base(request));
        return $"{(site.Scheme == Uri.UriSchemeHttps ? "wss" : "ws")}://{site.Authority}";
    }

    private string Absolute(HttpRequest request, string url)
        => MediaUrls.IsExternal(url) ? url : urls.Absolute(request, url.StartsWith('/') ? url : $"/{url}");
}
