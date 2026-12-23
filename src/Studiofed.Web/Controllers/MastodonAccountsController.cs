using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Mastodon's accounts and follow requests (docs.joinmastodon.org/methods/accounts, /follow_requests). Accounts are
/// people here and remote actors stored here. An account's statuses are its posts and boosts; comments aren't listed,
/// and nothing is ever pinned. Follower and following lists are given only for the caller's own account, as
/// Studiofed shows them only to their owner.
/// </summary>
[AppScopes(Read = AppScopes.Read, Write = AppScopes.WriteFollows)]
[ApiController]
public sealed class MastodonAccountsController(
    AppDbContext db,
    IAuthService authService,
    IImageRepository images,
    IFollows follows,
    ILocalBoosts localBoosts,
    IFollowRequestRepository followRequests,
    IActivityPubService activityPub,
    IActivityRepository activities,
    MastodonEntities entities,
    MastodonLookup lookup,
    PublicUrls urls,
    IOptions<FederationOptions>? options = null) : ControllerBase
{
    /// <summary>The caller's own account, with its <c>source</c> (the bio as written, and posting defaults).</summary>
    [HttpGet("/api/v1/accounts/verify_credentials")]
    [AppScope(AppScopes.Profile)]
    public async Task<IActionResult> VerifyCredentials(CancellationToken cancellationToken)
    {
        var user = await ViewerUserAsync(cancellationToken);
        if (user is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var account = JsonSerializer.SerializeToNode(await entities.AccountAsync(Request, new AccountRef(user), cancellationToken))!;
        account["source"] = JsonSerializer.SerializeToNode(new
        {
            privacy = "public",
            sensitive = user.MarkSensitiveByDefault,
            language = string.Empty,
            note = user.Summary,
            fields = Array.Empty<object>(),
            follow_requests_count = await db.FollowRequests.CountAsync(x => x.LocalUserId == user.Id && !x.Approved && !x.Rejected, cancellationToken)
        });
        return Ok(account);
    }

    /// <summary>
    /// Changes the caller's profile as the website's settings do: <c>display_name</c>, <c>note</c> (the bio),
    /// <c>locked</c> (approve followers), <c>avatar</c>, <c>header</c> and <c>source[sensitive]</c>. Studiofed has no
    /// profile fields, so those are ignored. Answers with the account, as verify_credentials does.
    /// </summary>
    [HttpPatch("/api/v1/accounts/update_credentials")]
    [AppScope(AppScopes.WriteProfile)]
    // An avatar and a header, each up to the website's 10 MB, plus the text fields.
    [RequestSizeLimit(UpdateCredentialsLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = UpdateCredentialsLimit)]
    public async Task<IActionResult> UpdateCredentials([FromServices] IServiceProvider services, CancellationToken cancellationToken)
    {
        if (await ViewerUserAsync(cancellationToken) is not { } user)
        {
            return MastodonErrors.Unauthorized();
        }

        var parameters = await MastodonParameters.ReadAsync(Request, cancellationToken);
        var profile = ActivatorUtilities.CreateInstance<ApiProfileController>(services);
        profile.ControllerContext = ControllerContext;

        // Each picture is checked and stored first, so a bad one refuses the whole change before any of it is saved.
        string? avatarKey = null;
        string? headerKey = null;
        async Task DiscardAsync()
        {
            await profile.DiscardAvatarAsync(avatarKey, cancellationToken);
            await profile.DiscardHeaderAsync(headerKey, cancellationToken);
        }

        foreach (var (name, header) in new[] { ("avatar", false), ("header", true) })
        {
            if (parameters.Files?.GetFile(name) is not { } file)
            {
                continue;
            }

            if (file.Length > ApiProfileController.MaxPictureBytes)
            {
                await DiscardAsync();
                return MastodonErrors.Unprocessable($"Validation failed: {name} must be at most 10 MB.");
            }

            var (key, error) = header ? await profile.StoreHeaderAsync(file, cancellationToken) : await profile.StoreAvatarAsync(file, cancellationToken);
            if (error is not null)
            {
                await DiscardAsync();
                return MastodonErrors.Unprocessable($"Validation failed: {name}: {error}");
            }

            (header ? ref headerKey : ref avatarKey) = key;
        }

        var values = parameters.Values;
        var locked = parameters.Flag("locked");
        var sensitive = parameters.Flag("source[sensitive]");
        if (values.ContainsKey("display_name") || values.ContainsKey("note") || locked is not null || sensitive is not null)
        {
            var updated = await profile.Update(
                new UpdateProfileRequest(
                    DisplayName: values.GetValueOrDefault("display_name"),
                    Summary: values.GetValueOrDefault("note"),
                    ManuallyApprovesFollowers: locked,
                    MarkSensitiveByDefault: sensitive),
                cancellationToken);
            if (Refused(updated) is { } error)
            {
                await DiscardAsync();
                return error;
            }
        }

        // Loaded again after Update, so setting the pictures keeps its changes.
        var current = await profile.ResolveCurrentUserAsync(cancellationToken) ?? user;
        if (avatarKey is not null)
        {
            await profile.SetAvatarAsync(current, avatarKey, cancellationToken);
        }

        if (headerKey is not null)
        {
            await profile.ReplaceHeaderAsync(current, headerKey, cancellationToken);
        }

        return await VerifyCredentials(cancellationToken);
    }

    private const long UpdateCredentialsLimit = (2 * ApiProfileController.MaxPictureBytes) + 1_000_000;

    /// <summary>Removes the caller's header, as the website's settings can. Answers with the account.</summary>
    [HttpDelete("/api/v1/profile/header")]
    [AppScope(AppScopes.WriteProfile)]
    public async Task<IActionResult> RemoveHeader([FromServices] IServiceProvider services, CancellationToken cancellationToken)
    {
        if (await ViewerUserAsync(cancellationToken) is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var profile = ActivatorUtilities.CreateInstance<ApiProfileController>(services);
        profile.ControllerContext = ControllerContext;
        return Refused(await profile.RemoveHeader(cancellationToken)) ?? await VerifyCredentials(cancellationToken);
    }

    // A local account, or a remote one already stored, by handle (@name, @name@server) or actor address. Never fetches.
    private async Task<FollowTarget?> StoredAsync(string acct, bool remoteAllowed, CancellationToken cancellationToken)
    {
        if (Uri.TryCreate(acct, UriKind.Absolute, out _))
        {
            var byUri = remoteAllowed ? await db.RemoteActors.AsNoTracking().FirstOrDefaultAsync(x => x.Uri == acct, cancellationToken) : null;
            return byUri is null || await DomainBlocks.IsSuspendedAsync(db, byUri.Domain, cancellationToken) ? null : new FollowTarget(null, byUri);
        }

        var parts = acct.TrimStart('@').ToLowerInvariant().Split('@');
        if (parts.Length == 1 || (parts.Length == 2 && urls.IsLocalHost(parts[1], Request)))
        {
            var name = parts[0];
            var local = await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(x => x.Username.ToLower() == name, cancellationToken);
            return local is null ? null : new FollowTarget(local, null);
        }

        if (parts.Length != 2 || !remoteAllowed || await DomainBlocks.IsSuspendedAsync(db, parts[1], cancellationToken))
        {
            return null;
        }

        var remote = await db.RemoteActors.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Username.ToLower() == parts[0] && x.Domain.ToLower() == parts[1], cancellationToken);
        return remote is null ? null : new FollowTarget(null, remote);
    }

    // The website's refusal, as Mastodon's 422 with its message.
    private static IActionResult? Refused(IActionResult result)
    {
        if (result is not ObjectResult { StatusCode: >= 400 } refused)
        {
            return null;
        }

        var body = JsonSerializer.SerializeToElement(refused.Value, JsonSerializerOptions.Web);
        var message = body.ValueKind == JsonValueKind.Object
            ? new[] { "error", "detail", "title" }.Select(x => body.TryGetProperty(x, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null).FirstOrDefault(x => x is not null)
            : null;
        return MastodonErrors.Unprocessable($"Validation failed: {message ?? "the profile couldn't be changed."}");
    }

    /// <summary>The caller's posting and reading preferences, as Mastodon names them.</summary>
    [HttpGet("/api/v1/preferences")]
    [AppScope(AppScopes.Profile)]
    public async Task<IActionResult> Preferences(CancellationToken cancellationToken)
    {
        var user = await ViewerUserAsync(cancellationToken);
        if (user is null)
        {
            return MastodonErrors.Unauthorized();
        }

        return Ok(new Dictionary<string, object?>
        {
            ["posting:default:visibility"] = "public",
            ["posting:default:sensitive"] = user.MarkSensitiveByDefault,
            ["posting:default:language"] = null,
            ["reading:expand:media"] = user.ShowSensitiveMedia ? "show_all" : "default",
            ["reading:expand:spoilers"] = user.ExpandContentWarnings,
            ["reading:autoplay:gifs"] = user.AutoPlayAnimations
        });
    }

    [HttpGet("/api/v1/accounts/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var (remoteAllowed, _) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var (local, remote) = await lookup.FindAccountAsync(id, remoteAllowed, cancellationToken);
        return local is null && remote is null
            ? MastodonErrors.NotFound()
            : Ok(await entities.AccountAsync(Request, new AccountRef(local, remote), cancellationToken));
    }

    /// <summary>
    /// Finds an account by <c>acct</c>: a username here, or user@server. An account elsewhere that isn't stored yet
    /// is fetched from its server.
    /// </summary>
    /// <summary>
    /// An account by handle or address. Only a signed-in viewer who may see remote content makes the server fetch an
    /// account it doesn't have; anyone else finds only local accounts and remote ones already stored, so the
    /// endpoint can't be used to make the server contact other hosts.
    /// </summary>
    [HttpGet("/api/v1/accounts/lookup")]
    public async Task<IActionResult> Lookup([FromQuery] string? acct, CancellationToken cancellationToken)
    {
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var target = string.IsNullOrWhiteSpace(acct) ? null
            : viewer is not null && remoteAllowed ? await follows.ResolveAsync(acct, Request, cancellationToken)
            : await StoredAsync(acct.Trim(), remoteAllowed, cancellationToken);
        if (target?.Remote is not null && !remoteAllowed)
        {
            target = null;
        }

        return target is null || target.Local is { DeletedUtc: not null } or { SuspendedUtc: not null }
            ? MastodonErrors.NotFound()
            : Ok(await entities.AccountAsync(Request, new AccountRef(target.Local, target.Remote), cancellationToken));
    }

    [HttpGet("/api/v1/accounts/relationships")]
    public async Task<IActionResult> Relationships(CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var targets = new List<(string Id, LocalUser? Local, RemoteActor? Remote)>();
        foreach (var raw in Request.Query["id[]"].Concat(Request.Query["id"]).Distinct().Take(MastodonPage.MaxLimit))
        {
            var (local, remote) = Guid.TryParse(raw, out var id) ? await lookup.FindAccountAsync(id, remoteAllowed: true, cancellationToken) : (null, null);
            targets.Add((raw!, local, remote));
        }

        return Ok(await entities.RelationshipsAsync(viewer.Id, targets, cancellationToken));
    }

    /// <summary>
    /// The account's posts, and for someone here their boosts too, newest first, as the caller may see them.
    /// <c>pinned=true</c> is always empty, and <c>exclude_reblogs</c> leaves boosts out.
    /// </summary>
    [HttpGet("/api/v1/accounts/{id:guid}/statuses")]
    public async Task<IActionResult> Statuses(Guid id, [FromQuery] bool pinned = false, [FromQuery(Name = "exclude_reblogs")] bool excludeReblogs = false, CancellationToken cancellationToken = default)
    {
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var (local, remote) = await lookup.FindAccountAsync(id, remoteAllowed, cancellationToken);
        if (local is null && remote is null)
        {
            return MastodonErrors.NotFound();
        }

        if (pinned)
        {
            return Ok(Array.Empty<object>());
        }

        var page = await MastodonPage.ReadAsync(Request, x => lookup.StatusTimeAsync(x, cancellationToken));
        List<TimelineEntry> entries;
        if (local is not null)
        {
            var audience = await follows.AudienceAsync(local.Username, viewer, cancellationToken);
            var posts = await images.ListForUserAsync(local.Username, page.Limit, audience, page.Before, cancellationToken);
            var boosted = excludeReblogs ? [] : await localBoosts.ListForUserAsync(local.Username, page.Before, page.Limit, cancellationToken);
            entries = [.. posts.Select(p => new TimelineEntry(p.CreatedUtc, p, null))
                .Concat(boosted.Select(b => new TimelineEntry(b.BoostedUtc, b.Post, b.RemotePost, LocalBoost: b)))
                .GroupBy(x => x.PostId)
                .Select(g => g.MaxBy(x => x.At)!)
                .OrderByDescending(x => x.At)
                .Take(page.Limit)];
        }
        else
        {
            var query = ApiRemotePostsController.VisibleTo(db, viewer?.Id, followedOnly: false).Where(x => x.RemoteActorId == remote!.Id);
            if (page.Before is { } before)
            {
                query = query.Where(x => x.PublishedUtc < before);
            }

            var posts = await query.OrderByDescending(x => x.PublishedUtc).Take(page.Limit).ToListAsync(cancellationToken);
            await DomainBlocks.HideRejectedMediaAsync(db, posts, cancellationToken);
            entries = [.. posts.Select(p => new TimelineEntry(p.PublishedUtc, null, p))];
        }

        var sources = page.Newer(entries, e => e.At).Select(StatusSource.From).ToList();
        MastodonPage.SetLink(Request, urls, [.. sources.Select(s => (s.Reblog?.Id ?? s.Id).ToString())]);
        return Ok(await entities.StatusesAsync(Request, sources, viewer?.Id, cancellationToken));
    }

    /// <summary>The caller's approved followers, newest first. Empty for anyone else's account.</summary>
    [HttpGet("/api/v1/accounts/{id:guid}/followers")]
    public async Task<IActionResult> Followers(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer?.Id != id)
        {
            return Ok(Array.Empty<object>());
        }

        var rows = db.FollowRequests.AsNoTracking().Include(x => x.FollowerUser).Where(x => x.LocalUserId == id && x.Approved && !x.Rejected);
        var page = await MastodonPage.ReadAsync(Request, async x => await rows.Where(r => r.Id == x).Select(r => (DateTimeOffset?)(r.ApprovedUtc ?? r.CreatedUtc)).FirstOrDefaultAsync(cancellationToken), maxLimit: 80);
        if (page.Before is { } before)
        {
            rows = rows.Where(x => (x.ApprovedUtc ?? x.CreatedUtc) < before);
        }

        var list = await rows.OrderByDescending(x => x.ApprovedUtc ?? x.CreatedUtc).Take(page.Limit).ToListAsync(cancellationToken);
        list = [.. page.Newer(list, x => x.ApprovedUtc ?? x.CreatedUtc)];
        MastodonPage.SetLink(Request, urls, [.. list.Select(x => x.Id.ToString())]);
        return Ok(await entities.AccountsAsync(Request, [.. list.Select(x => x.FollowerUser is { } user ? new AccountRef(user) : new AccountRef(Uri: x.RemoteActorId))], cancellationToken));
    }

    /// <summary>Who the caller follows, here and elsewhere, newest first. Empty for anyone else's account.</summary>
    [HttpGet("/api/v1/accounts/{id:guid}/following")]
    public async Task<IActionResult> Following(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer?.Id != id)
        {
            return Ok(Array.Empty<object>());
        }

        var localRows = db.FollowRequests.AsNoTracking().Include(x => x.LocalUser).Where(x => x.FollowerUserId == id && x.Approved && !x.Rejected);
        var remoteRows = db.RemoteFollows.AsNoTracking().Include(x => x.RemoteActor).Where(x => x.LocalUserId == id && x.State == RemoteFollowState.Accepted);
        var page = await MastodonPage.ReadAsync(
            Request,
            async x => await localRows.Where(r => r.Id == x).Select(r => (DateTimeOffset?)(r.ApprovedUtc ?? r.CreatedUtc)).FirstOrDefaultAsync(cancellationToken)
                       ?? await remoteRows.Where(r => r.Id == x).Select(r => (DateTimeOffset?)(r.AcceptedUtc ?? r.CreatedUtc)).FirstOrDefaultAsync(cancellationToken),
            maxLimit: 80);
        if (page.Before is { } before)
        {
            localRows = localRows.Where(x => (x.ApprovedUtc ?? x.CreatedUtc) < before);
            remoteRows = remoteRows.Where(x => (x.AcceptedUtc ?? x.CreatedUtc) < before);
        }

        var local = await localRows.OrderByDescending(x => x.ApprovedUtc ?? x.CreatedUtc).Take(page.Limit).ToListAsync(cancellationToken);
        var remote = await remoteRows.OrderByDescending(x => x.AcceptedUtc ?? x.CreatedUtc).Take(page.Limit).ToListAsync(cancellationToken);
        var list = local.Select(x => (Id: x.Id, At: x.ApprovedUtc ?? x.CreatedUtc, Account: new AccountRef(x.LocalUser)))
            .Concat(remote.Select(x => (Id: x.Id, At: x.AcceptedUtc ?? x.CreatedUtc, Account: new AccountRef(Remote: x.RemoteActor))))
            .OrderByDescending(x => x.At)
            .Take(page.Limit);
        var shown = page.Newer(list, x => x.At).ToList();
        MastodonPage.SetLink(Request, urls, [.. shown.Select(x => x.Id.ToString())]);
        return Ok(await entities.AccountsAsync(Request, [.. shown.Select(x => x.Account)], cancellationToken));
    }

    /// <summary>Follows the account, or asks to when it approves followers. Answers with the relationship.</summary>
    [HttpPost("/api/v1/accounts/{id:guid}/follow")]
    public Task<IActionResult> Follow(Guid id, CancellationToken cancellationToken) => SetFollowAsync(id, follow: true, cancellationToken);

    [HttpPost("/api/v1/accounts/{id:guid}/unfollow")]
    public Task<IActionResult> Unfollow(Guid id, CancellationToken cancellationToken) => SetFollowAsync(id, follow: false, cancellationToken);

    /// <summary>Nothing is featured on Studiofed.</summary>
    [HttpGet("/api/v1/accounts/{id:guid}/featured_tags")]
    public IActionResult FeaturedTags(Guid id) => Ok(Array.Empty<object>());

    /// <summary>Studiofed has no lists.</summary>
    [HttpGet("/api/v1/accounts/{id:guid}/lists")]
    public IActionResult Lists(Guid id) => Ok(Array.Empty<object>());

    /// <summary>People asking to follow the caller, newest first.</summary>
    [HttpGet("/api/v1/follow_requests")]
    public async Task<IActionResult> FollowRequests(CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var rows = db.FollowRequests.AsNoTracking().Include(x => x.FollowerUser).Where(x => x.LocalUserId == viewer.Id && !x.Approved && !x.Rejected);
        var page = await MastodonPage.ReadAsync(Request, async x => await rows.Where(r => r.Id == x).Select(r => (DateTimeOffset?)r.CreatedUtc).FirstOrDefaultAsync(cancellationToken), maxLimit: 80);
        if (page.Before is { } before)
        {
            rows = rows.Where(x => x.CreatedUtc < before);
        }

        var list = await rows.OrderByDescending(x => x.CreatedUtc).Take(page.Limit).ToListAsync(cancellationToken);
        list = [.. page.Newer(list, x => x.CreatedUtc)];
        MastodonPage.SetLink(Request, urls, [.. list.Select(x => x.Id.ToString())]);
        return Ok(await entities.AccountsAsync(Request, [.. list.Select(x => x.FollowerUser is { } user ? new AccountRef(user) : new AccountRef(Uri: x.RemoteActorId))], cancellationToken));
    }

    /// <summary>Approves the account's request to follow the caller. Answers with the relationship.</summary>
    [HttpPost("/api/v1/follow_requests/{id:guid}/authorize")]
    public Task<IActionResult> Authorize(Guid id, CancellationToken cancellationToken) => DecideAsync(id, approve: true, cancellationToken);

    [HttpPost("/api/v1/follow_requests/{id:guid}/reject")]
    public Task<IActionResult> Reject(Guid id, CancellationToken cancellationToken) => DecideAsync(id, approve: false, cancellationToken);

    private async Task<IActionResult> DecideAsync(Guid accountId, bool approve, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var (local, remote) = await lookup.FindAccountAsync(accountId, remoteAllowed: true, cancellationToken);
        var pending = local is null && remote is null ? null : await db.FollowRequests.AsNoTracking()
            .Where(x => x.LocalUserId == viewer.Id && !x.Approved && !x.Rejected)
            .Where(x => local != null ? x.FollowerUserId == local.Id : x.FollowerUserId == null && x.RemoteActorId == remote!.Uri)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (pending is null)
        {
            return MastodonErrors.NotFound();
        }

        var decided = approve
            ? await followRequests.ApproveForUserAsync(pending.Value, viewer.Id, cancellationToken)
            : await followRequests.RejectForUserAsync(pending.Value, viewer.Id, null, cancellationToken);
        if (decided?.LocalUser is null)
        {
            return MastodonErrors.NotFound();
        }

        await ApiProfileController.QueueFollowResponseAsync(activityPub, activities, Request, decided, decided.LocalUser, approve, cancellationToken);
        return Ok((await entities.RelationshipsAsync(viewer.Id, [(accountId.ToString(), local, remote)], cancellationToken))[0]);
    }

    private async Task<IActionResult> SetFollowAsync(Guid id, bool follow, CancellationToken cancellationToken)
    {
        var user = await ViewerUserAsync(cancellationToken);
        if (user is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var (local, remote) = await lookup.FindAccountAsync(id, remoteAllowed: true, cancellationToken);
        if (local is null && remote is null)
        {
            return MastodonErrors.NotFound();
        }

        if (local?.Id == user.Id)
        {
            return MastodonErrors.Unprocessable("You can't follow yourself.");
        }

        var target = new FollowTarget(local, remote);
        if (follow)
        {
            await follows.FollowAsync(Request, user, target, cancellationToken);
        }
        else
        {
            await follows.UnfollowAsync(Request, user, target, cancellationToken);
        }

        return Ok((await entities.RelationshipsAsync(user.Id, [(id.ToString(), local, remote)], cancellationToken))[0]);
    }

    private async Task<LocalUser?> ViewerUserAsync(CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        return viewer is null ? null : await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == viewer.Id, cancellationToken);
    }
}
