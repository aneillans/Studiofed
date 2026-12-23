using Studiofed.Web.Middleware;
using System.Net.Mail;
using System.Text.Json;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Controllers;

[AppScopes(Read = AppScopes.Read, Write = AppScopes.WriteProfile)]
[ApiController]
[Route("api/profile")]
public sealed class ApiProfileController(
    IAuthService authService,
    IUserRepository userRepository,
    IFollowRequestRepository followRequestRepository,
    IMediaStorage mediaStorage,
    IActivityPubService activityPubService,
    IActivityRepository activityRepository,
    ILogger<ApiProfileController> logger,
    IImageProcessor? imageProcessor = null,
    Data.AppDbContext? db = null,
    IMentions? mentions = null) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        var user = await ResolveCurrentUserAsync(cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        return Ok(BuildProfile(user));
    }

    /// <summary>Changes the fields that are present; a missing (null) field is left as it is.</summary>
    [HttpPut]
    public async Task<IActionResult> Update([FromBody] UpdateProfileRequest requestBody, CancellationToken cancellationToken)
    {
        var user = await ResolveCurrentUserAsync(cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        // An app can change the profile, never the email address (with it, the password could be reset).
        if (requestBody.Email is not null && AppAuthorizations.IsAppToken(Request.Headers.Authorization.ToString()))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Apps can't change the email address." });
        }

        string? normalizedEmail = null;
        if (requestBody.Email is not null)
        {
            if (string.IsNullOrWhiteSpace(requestBody.Email))
            {
                return ValidationProblem("email is required.");
            }

            normalizedEmail = requestBody.Email.Trim().ToLowerInvariant();
            if (!IsValidEmail(normalizedEmail))
            {
                return ValidationProblem("email is invalid.");
            }

            var existing = await userRepository.FindByEmailAsync(normalizedEmail, cancellationToken);
            if (existing is not null && existing.Id != user.Id)
            {
                return Conflict(new { error = "Email is already registered." });
            }
        }

        var displayName = requestBody.DisplayName?.Trim();
        if (displayName?.Length > ProfileLimits.MaxDisplayNameLength)
        {
            return ValidationProblem($"Display name can be at most {ProfileLimits.MaxDisplayNameLength} characters.");
        }

        var summary = requestBody.Summary?.Trim();
        if (summary?.Length > ProfileLimits.MaxSummaryLength)
        {
            return ValidationProblem($"Bio can be at most {ProfileLimits.MaxSummaryLength} characters.");
        }

        if (!PhotoLicenses.TryParse(requestBody.DefaultLicense, out var defaultLicense))
        {
            return ValidationProblem($"defaultLicense must be one of: {string.Join(", ", PhotoLicenses.All.Select(x => x.Code))}.");
        }

        if (Parse(requestBody.WatermarkPosition, WatermarkOptions.Positions, "watermarkPosition", out var position) is { } positionError)
        {
            return ValidationProblem(positionError);
        }

        if (Parse(requestBody.WatermarkStyle, WatermarkOptions.Styles, "watermarkStyle", out var style) is { } styleError)
        {
            return ValidationProblem(styleError);
        }

        if (Parse(requestBody.WatermarkSize, WatermarkOptions.Sizes, "watermarkSize", out var size) is { } sizeError)
        {
            return ValidationProblem(sizeError);
        }

        // Looked up even when the bio is unchanged, so saving again finds accounts that couldn't be reached before.
        var summaryMentions = summary is null || mentions is null
            ? user.SummaryMentions
            : await mentions.ResolveAsync(Request, summary, user.SummaryMentions, cancellationToken);

        var wasManual = !user.AutoApproveFollows;
        var previousLook = (user.WatermarkLicense, user.WatermarkHandle, user.WatermarkPosition, user.WatermarkStyle, user.WatermarkSize);
        var federatedChange = (displayName is not null && displayName != user.DisplayName)
            || (summary is not null && summary != user.Summary)
            || !summaryMentions.SequenceEqual(user.SummaryMentions)
            || (requestBody.ManuallyApprovesFollowers is { } manual && manual != wasManual)
            || (defaultLicense is { } license && license != user.DefaultLicense);

        user.ShowSensitiveMedia = requestBody.ShowSensitiveMedia ?? user.ShowSensitiveMedia;
        user.ExpandContentWarnings = requestBody.ExpandContentWarnings ?? user.ExpandContentWarnings;
        user.AutoPlayAnimations = requestBody.AutoPlayAnimations ?? user.AutoPlayAnimations;
        user.MarkSensitiveByDefault = requestBody.MarkSensitiveByDefault ?? user.MarkSensitiveByDefault;
        user.DefaultLicense = defaultLicense ?? user.DefaultLicense;
        user.WatermarkLicense = requestBody.WatermarkLicense ?? user.WatermarkLicense;
        user.WatermarkHandle = requestBody.WatermarkHandle ?? user.WatermarkHandle;
        user.WatermarkPosition = position ?? user.WatermarkPosition;
        user.WatermarkStyle = style ?? user.WatermarkStyle;
        user.WatermarkSize = size ?? user.WatermarkSize;
        if ((user.WatermarkLicense, user.WatermarkHandle, user.WatermarkPosition, user.WatermarkStyle, user.WatermarkSize) != previousLook)
        {
            // Every rendition of this account's images now carries the wrong watermark: the sweep deletes them and
            // makes new ones (RenditionSweep). The domain is kept for servers without a configured public URL.
            user.RenditionSweepRequestedUtc = DateTimeOffset.UtcNow;
            user.RenditionSweepDomain = Watermarks.HandleDomain(Request);
        }
        user.Email = normalizedEmail ?? user.Email;
        user.DisplayName = displayName ?? user.DisplayName;
        user.Summary = summary ?? user.Summary;
        user.SummaryMentions = summaryMentions;
        if (requestBody.ManuallyApprovesFollowers is { } manuallyApproves)
        {
            user.AutoApproveFollows = !manuallyApproves;
        }

        await userRepository.UpdateAsync(user, cancellationToken);

        // As on Mastodon, opening up an account lets everyone who was waiting in.
        if (wasManual && user.AutoApproveFollows)
        {
            var waiting = await followRequestRepository.ListPendingForUserAsync(user.Id, 1000, cancellationToken);
            foreach (var pending in waiting)
            {
                if (await followRequestRepository.ApproveForUserAsync(pending.Id, user.Id, cancellationToken) is { } approved)
                {
                    await QueueAcceptAsync(approved, user, cancellationToken);
                }
            }
        }

        if (federatedChange)
        {
            await EnqueueProfileUpdateFanoutAsync(user, cancellationToken);
        }

        return Ok(new { user = BuildProfile(user) });
    }

    [HttpPost("image")]
    [RequestSizeLimit(10_000_000)]
    public async Task<IActionResult> UploadProfileImage([FromForm] IFormFile file, CancellationToken cancellationToken)
    {
        var user = await ResolveCurrentUserAsync(cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        if (file.Length <= 0)
        {
            return ValidationProblem("file is required.");
        }

        if (string.IsNullOrWhiteSpace(file.ContentType)
            || !file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return ValidationProblem("file must be an image.");
        }

        string objectKey;
        if (imageProcessor is null)
        {
            objectKey = await mediaStorage.SaveAsync(file, cancellationToken);
        }
        else
        {
            // Only two small squares are kept (see Avatars): the upload itself is never shown at full size.
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, cancellationToken);
            if (Avatars.Create(imageProcessor, buffer.ToArray()) is not { } pictures)
            {
                return ValidationProblem("file must be an image.");
            }

            objectKey = await Avatars.SaveAsync(mediaStorage, pictures, cancellationToken);
        }

        var previous = MediaUrls.ExtractAvatarObjectKey(user.IconUrl);
        user.IconUrl = objectKey;
        await userRepository.UpdateAsync(user, cancellationToken);
        await EnqueueProfileUpdateFanoutAsync(user, cancellationToken);
        await Avatars.DeleteAsync(mediaStorage, previous, logger, cancellationToken);

        return Ok(new { user = BuildProfile(user) });
    }

    [HttpGet("followers")]
    public async Task<IActionResult> Followers([FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        var user = await ResolveCurrentUserAsync(cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var pending = await followRequestRepository.ListPendingForUserAsync(user.Id, safeLimit, cancellationToken);
        var approved = await followRequestRepository.ListApprovedForUserAsync(user.Id, safeLimit, cancellationToken);

        var page = pending
            .Concat(approved)
            .OrderByDescending(x => x.ApprovedUtc ?? x.CreatedUtc)
            .Take(safeLimit)
            .ToList();

        // Remote followers as their actors describe themselves: an actor's URL needn't hold its username (Iceshrimp,
        // Misskey and others use ids there), so the handle comes from the stored actor (preferredUsername).
        var actorUris = page.Where(x => x.FollowerUserId is null).Select(x => x.RemoteActorId).Distinct().ToList();
        var actors = db is null || actorUris.Count == 0
            ? new Dictionary<string, RemoteActor>()
            : await db.RemoteActors.AsNoTracking().Where(a => actorUris.Contains(a.Uri)).ToDictionaryAsync(a => a.Uri, cancellationToken);
        if (db is not null)
        {
            await CustomEmojis.AttachAsync(db, [.. page.Select(x => x.FollowerUser), .. actors.Values], cancellationToken);
        }

        var rows = page
            .Select(x => new
            {
                x.Id,
                x.RemoteActorId,
                x.RemoteInbox,
                remoteHandle = actors.GetValueOrDefault(x.RemoteActorId)?.Handle,
                remoteDisplayName = actors.GetValueOrDefault(x.RemoteActorId) is { } actor && !string.IsNullOrWhiteSpace(actor.DisplayName) ? actor.DisplayName : null,
                remoteAvatarUrl = actors.GetValueOrDefault(x.RemoteActorId)?.AvatarUrl,
                remoteProfileUrl = actors.GetValueOrDefault(x.RemoteActorId)?.ProfileUrl,
                // Followers on this server, so the page can name and link them.
                localUsername = x.FollowerUser?.Username,
                localDisplayName = x.FollowerUser is null ? null : string.IsNullOrWhiteSpace(x.FollowerUser.DisplayName) ? x.FollowerUser.Username : x.FollowerUser.DisplayName,
                localAvatarUrl = x.FollowerUser is null ? null : MediaUrls.ResolveAvatarUrl(x.FollowerUser.Username, x.FollowerUser.IconUrl),
                emojis = EmojiView.From(x.FollowerUser?.Emojis ?? actors.GetValueOrDefault(x.RemoteActorId)?.Emojis),
                x.Approved,
                x.Rejected,
                pending = !x.Approved && !x.Rejected,
                x.CreatedUtc,
                x.ApprovedUtc,
                x.RejectedUtc
            });

        return Ok(rows);
    }

    /// <summary>
    /// The newest things that happened to the caller, newest first: follows and follow requests, and appreciations,
    /// boosts and comments on their posts by other people.
    /// </summary>
    [HttpGet("activity")]
    public async Task<IActionResult> Activity([FromQuery] int limit = 10, CancellationToken cancellationToken = default)
    {
        var user = await ResolveCurrentUserAsync(cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        if (db is null)
        {
            return Ok(Array.Empty<object>());
        }

        var take = Math.Clamp(limit, 1, 50);
        var follows = await db.FollowRequests.AsNoTracking()
            .Where(x => x.LocalUserId == user.Id && !x.Rejected)
            .OrderByDescending(x => x.CreatedUtc).Take(take)
            .Select(x => new ActivityRow(x.Approved ? "follow" : "followRequest", x.CreatedUtc, x.FollowerUser, x.RemoteActorId, null, null, null, null))
            .ToListAsync(cancellationToken);
        var likes = await db.LikeActivities.AsNoTracking()
            .Where(x => x.Post!.OwnerId == user.Id && x.LocalUserId != user.Id)
            .OrderByDescending(x => x.CreatedUtc).Take(take)
            .Select(x => new ActivityRow("like", x.CreatedUtc, x.LocalUser, x.RemoteActorId, x.PostId, x.Post!.Caption, null, null))
            .ToListAsync(cancellationToken);
        var boosts = await db.AnnounceActivities.AsNoTracking()
            .Where(x => x.Post!.OwnerId == user.Id && x.LocalUserId != user.Id)
            .OrderByDescending(x => x.CreatedUtc).Take(take)
            .Select(x => new ActivityRow("boost", x.CreatedUtc, x.LocalUser, x.RemoteActorId, x.PostId, x.Post!.Caption, null, null))
            .ToListAsync(cancellationToken);
        var comments = await db.Comments.AsNoTracking()
            .Where(x => x.PostId != null && x.Post!.OwnerId == user.Id && x.LocalUserId != user.Id)
            .OrderByDescending(x => x.CreatedUtc).Take(take)
            .Select(x => new ActivityRow("comment", x.CreatedUtc, x.LocalUser, x.RemoteActorId, x.PostId, x.Post!.Caption, x.Content, x.ContentWarning))
            .ToListAsync(cancellationToken);

        var page = follows.Concat(likes).Concat(boosts).Concat(comments)
            .Where(x => x.Local is not null || !string.IsNullOrEmpty(x.RemoteActorId))
            .OrderByDescending(x => x.At)
            .Take(take)
            .ToList();

        var actorUris = page.Where(x => x.Local is null).Select(x => x.RemoteActorId!).Distinct().ToList();
        var actors = actorUris.Count == 0
            ? new Dictionary<string, RemoteActor>()
            : await db.RemoteActors.AsNoTracking().Where(a => actorUris.Contains(a.Uri)).ToDictionaryAsync(a => a.Uri, cancellationToken);

        // Captions are the caller's own; a comment's emoji are its author's server's.
        var captions = page.Select(x => new EmojiText(string.Empty, x.Caption)).ToList();
        var commentTexts = page.Select(x => new EmojiText(x.Local is null ? CustomEmojis.DomainOf(x.RemoteActorId) : string.Empty, x.Text, x.ContentWarning)).ToList();
        await CustomEmojis.AttachAsync(db, [.. captions, .. commentTexts, .. page.Select(x => x.Local), .. actors.Values], cancellationToken);

        return Ok(page.Select((x, i) =>
        {
            // Local people are linked by their page here; the handle needs no domain.
            var account = x.Local is { } local
                ? new AccountSummary(false, $"@{local.Username}", local.Username, string.IsNullOrWhiteSpace(local.DisplayName) ? local.Username : local.DisplayName, MediaUrls.ResolveAvatarUrl(local.Username, local.IconUrl), $"/@{local.Username}", EmojiView.From(local.Emojis))
                : AccountSummary.RemoteOrUri(x.RemoteActorId!, actors);
            return new
            {
                kind = x.Kind,
                at = x.At,
                account = new { remote = account.IsRemote, account.Handle, account.DisplayName, account.AvatarUrl, account.ProfileUrl, emojis = account.Emojis ?? [] },
                post = x.PostId is { } postId ? new { id = postId, caption = Excerpt(x.Caption, 60), emojis = EmojiView.From(captions[i].Emojis) } : null,
                comment = x.Kind == "comment" ? new { text = x.ContentWarning is null ? Excerpt(x.Text, 140) : null, x.ContentWarning, emojis = EmojiView.From(commentTexts[i].Emojis) } : null
            };
        }));
    }

    private sealed record ActivityRow(string Kind, DateTimeOffset At, LocalUser? Local, string? RemoteActorId, Guid? PostId, string? Caption, string? Text, string? ContentWarning);

    private static string? Excerpt(string? text, int max)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.Length <= max ? trimmed : string.Concat(trimmed.AsSpan(0, max - 1).TrimEnd(), "…");
    }

    [HttpPost("follows/{id:guid}/approve")]
    [AppScope(AppScopes.WriteFollows)]
    public async Task<IActionResult> ApproveFollow(Guid id, CancellationToken cancellationToken)
    {
        var authUser = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (authUser is null)
        {
            return Unauthorized();
        }

        var request = await followRequestRepository.ApproveForUserAsync(id, authUser.Id, cancellationToken);
        if (request?.LocalUser is null)
        {
            return NotFound();
        }

        await QueueAcceptAsync(request, request.LocalUser, cancellationToken);
        return Accepted(new { request.Id, status = "approved" });
    }

    [HttpPost("follows/{id:guid}/reject")]
    [AppScope(AppScopes.WriteFollows)]
    public async Task<IActionResult> RejectFollow(Guid id, [FromBody] ProfileRejectFollowRequest requestBody, CancellationToken cancellationToken)
    {
        var authUser = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (authUser is null)
        {
            return Unauthorized();
        }

        var request = await followRequestRepository.RejectForUserAsync(id, authUser.Id, requestBody.Reason, cancellationToken);
        if (request?.LocalUser is null)
        {
            return NotFound();
        }

        if (request.FollowerUserId is null)
        {
            var rejectPayload = activityPubService.BuildRejectFollowActivity(Request, request.LocalUser, request.RemoteActorId, request.ActivityId);
            await activityRepository.AddOutboundOnceAsync(new FederatedActivity
            {
                ActivityId = request.ResponseActivityId("reject"),
                Username = request.LocalUser.Username,
                Type = "Reject",
                PayloadJson = JsonSerializer.Serialize(rejectPayload),
                Direction = ActivityDirection.Outbound,
                DestinationInbox = request.RemoteInbox
            }, cancellationToken);
        }

        return Accepted(new { request.Id, status = "rejected", request.RejectionReason });
    }

    private async Task<LocalUser?> ResolveCurrentUserAsync(CancellationToken cancellationToken)
    {
        var authUser = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (authUser is null)
        {
            return null;
        }

        return await userRepository.FindByIdAsync(authUser.Id, cancellationToken);
    }

    // The signed-in user's own view: what the SPA keeps as its user, plus the editable profile settings.
    private static object BuildProfile(LocalUser user) => new
    {
        user.Id,
        user.Username,
        user.Email,
        IsAdmin = user.Role == UserRole.Admin,
        IsStaff = user.Role != UserRole.User,
        user.Role,
        IconUrl = MediaUrls.ResolveAvatarUrl(user.Username, user.IconUrl),
        user.DisplayName,
        user.Summary,
        ManuallyApprovesFollowers = !user.AutoApproveFollows,
        user.ShowSensitiveMedia,
        user.ExpandContentWarnings,
        user.AutoPlayAnimations,
        user.MarkSensitiveByDefault,
        DefaultLicense = user.DefaultLicense.Info().Code,
        user.WatermarkLicense,
        user.WatermarkHandle,
        WatermarkPosition = WatermarkOptions.Code(WatermarkOptions.Positions, user.WatermarkPosition),
        WatermarkStyle = WatermarkOptions.Code(WatermarkOptions.Styles, user.WatermarkStyle),
        WatermarkSize = WatermarkOptions.Code(WatermarkOptions.Sizes, user.WatermarkSize)
    };

    // A setting's API name, or an error naming the allowed ones. Null or empty means unchanged.
    private static string? Parse<T>(string? value, IReadOnlyDictionary<string, T> names, string field, out T? parsed) where T : struct, Enum
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (names.TryGetValue(value.Trim(), out var found))
        {
            parsed = found;
            return null;
        }

        return $"{field} must be one of: {string.Join(", ", names.Keys)}.";
    }

    // Local followers aren't sent anything: their follow is just a row here.
    private async Task QueueAcceptAsync(FollowRequest request, LocalUser user, CancellationToken cancellationToken)
    {
        if (request.FollowerUserId is not null)
        {
            return;
        }

        var acceptPayload = activityPubService.BuildAcceptFollowActivity(Request, user, request.RemoteActorId, request.ActivityId);
        await activityRepository.AddOutboundOnceAsync(new FederatedActivity
        {
            ActivityId = request.ResponseActivityId("accept"),
            Username = user.Username,
            Type = "Accept",
            PayloadJson = JsonSerializer.Serialize(acceptPayload),
            Direction = ActivityDirection.Outbound,
            DestinationInbox = request.RemoteInbox
        }, cancellationToken);
    }

    private async Task EnqueueProfileUpdateFanoutAsync(LocalUser user, CancellationToken cancellationToken)
    {
        try
        {
            await activityRepository.AddOutboundAsync(new FederatedActivity
            {
                ActivityId = $"profile-update-fanout:{user.Id}:{Guid.NewGuid():N}",
                Username = user.Username,
                Type = "ProfileUpdateFanout",
                PayloadJson = JsonSerializer.Serialize(new
                {
                    userId = user.Id,
                    username = user.Username,
                    scheme = Request.Scheme,
                    host = Request.Host.ToString()
                }),
                Direction = ActivityDirection.Outbound,
                DestinationInbox = null
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            // Profile updates stay successful even if enqueue fails; federation is best-effort.
            logger.LogWarning(ex, "Failed to enqueue profile update fanout for user {Username}.", user.Username);
        }
    }

    private static bool IsValidEmail(string email)
    {
        try
        {
            _ = new MailAddress(email);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Body of PUT /api/profile. The last three are viewing and posting preferences, kept here only: whether images
/// marked sensitive show without a cover, whether content warnings start expanded, and whether new posts start
/// out marked sensitive. All three default to off, as on Mastodon. <paramref name="DefaultLicense"/> is the licence
/// code new posts start with (also the actor's preferredLicense, so changing it updates the actor elsewhere);
/// <paramref name="WatermarkLicense"/> and <paramref name="WatermarkHandle"/> choose what's drawn along the bottom of
/// the owner's images (on and off by default); <paramref name="WatermarkPosition"/> (bottom-right, bottom-left,
/// bottom-center), <paramref name="WatermarkStyle"/> (strip, box, shadow) and <paramref name="WatermarkSize"/>
/// (small, medium, large) how it's drawn. Changing any of them replaces every rendition of the owner's images.
/// </summary>
public sealed record UpdateProfileRequest(
    string? Email = null,
    string? DisplayName = null,
    string? Summary = null,
    bool? ManuallyApprovesFollowers = null,
    bool? ShowSensitiveMedia = null,
    bool? ExpandContentWarnings = null,
    bool? AutoPlayAnimations = null,
    bool? MarkSensitiveByDefault = null,
    string? DefaultLicense = null,
    bool? WatermarkLicense = null,
    bool? WatermarkHandle = null,
    string? WatermarkPosition = null,
    string? WatermarkStyle = null,
    string? WatermarkSize = null);
public sealed record ProfileRejectFollowRequest(string? Reason);


