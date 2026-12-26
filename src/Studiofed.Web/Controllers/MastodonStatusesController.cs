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
/// Mastodon's statuses (docs.joinmastodon.org/methods/statuses). A status is a post here, a remote post or a comment.
/// Posting a status with <c>media_ids</c> makes a photo post; with <c>in_reply_to_id</c> instead, a comment on that
/// post (or, replying to a comment, on its post). Studiofed has no posts without photos, nor replies with them.
/// Comments can't be favourited, reblogged or edited.
/// </summary>
[AppScopes(Read = AppScopes.Read)]
[ApiController]
public sealed class MastodonStatusesController(
    AppDbContext db,
    IAuthService authService,
    ILikes likes,
    ILocalBoosts boosts,
    IComments comments,
    IImagePostingService posting,
    IImageRepository images,
    MediaUploads uploads,
    SubmissionKeys submissionKeys,
    IOptions<PostOptions> postOptions,
    MastodonEntities entities,
    MastodonLookup lookup,
    PublicUrls urls,
    IOptions<FederationOptions>? options = null) : ControllerBase
{
    [HttpGet("/api/v1/statuses/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var source = await lookup.FindStatusAsync(id, viewer, remoteAllowed, cancellationToken);
        return source is null ? MastodonErrors.NotFound() : Ok(await entities.StatusAsync(Request, source, viewer?.Id, cancellationToken));
    }

    /// <summary>A post's comments, oldest first, are its descendants; a comment's post is its only ancestor.</summary>
    [HttpGet("/api/v1/statuses/{id:guid}/context")]
    public async Task<IActionResult> Context(Guid id, CancellationToken cancellationToken)
    {
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var source = await lookup.FindStatusAsync(id, viewer, remoteAllowed, cancellationToken);
        if (source is null)
        {
            return MastodonErrors.NotFound();
        }

        if (source.Comment is { } comment)
        {
            var parent = await lookup.FindStatusAsync((comment.PostId ?? comment.RemotePostId)!.Value, viewer, remoteAllowed, cancellationToken);
            return Ok(new
            {
                ancestors = parent is null ? [] : await entities.StatusesAsync(Request, [parent], viewer?.Id, cancellationToken),
                descendants = Array.Empty<object>()
            });
        }

        var visible = await lookup.Comments()
            .Where(x => x.PostId == id || x.RemotePostId == id)
            .ReadableBy(db, viewer?.Id)
            .WithoutHiddenAuthorsAsync(db, viewer?.Id, cancellationToken);
        var replies = await visible
            .OrderBy(x => x.CreatedUtc)
            .Take(Comments.MaxListed)
            .ToListAsync(cancellationToken);
        return Ok(new
        {
            ancestors = Array.Empty<object>(),
            descendants = await entities.StatusesAsync(Request, [.. replies.Select(x => new StatusSource(Comment: x))], viewer?.Id, cancellationToken)
        });
    }

    /// <summary>
    /// Posts photos uploaded with POST /api/v2/media (<c>media_ids</c>), with <c>status</c> as the caption, or replies to
    /// a post or comment (<c>in_reply_to_id</c>) with a comment. <c>spoiler_text</c> is the content warning either way.
    /// Visibility maps back from Mastodon's (private is followers-only, direct is private). A post gets it as given; a
    /// comment gets it narrowed to its post's, and without it is as visible as the post. Sent again with the same
    /// Idempotency-Key header, it answers with the status already made (see <see cref="SubmissionKeys"/>).
    /// </summary>
    [HttpPost("/api/v1/statuses")]
    [AppScope(AppScopes.WritePosts, AppScopes.WriteComments)]
    public async Task<IActionResult> Create(CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var (key, keyError) = SubmissionKeys.Read(Request);
        if (keyError is not null)
        {
            return MastodonErrors.Unprocessable($"Validation failed: {keyError}");
        }

        var parameters = await MastodonParameters.ReadAsync(Request, cancellationToken);
        var values = parameters.Values;
        if (values.GetValueOrDefault("poll") is { Length: > 0 })
        {
            return MastodonErrors.Unprocessable("Studiofed doesn't have polls.");
        }

        // Refused rather than posted at once, which would publish something meant for later.
        if (values.GetValueOrDefault("scheduled_at") is { Length: > 0 })
        {
            return MastodonErrors.Unprocessable("Studiofed can't schedule posts.");
        }

        var text = values.GetValueOrDefault("status")?.Trim() ?? string.Empty;
        var warning = values.GetValueOrDefault("spoiler_text")?.Trim();
        warning = string.IsNullOrEmpty(warning) ? null : warning;
        var mediaIds = (values.GetValueOrDefault("media_ids") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hasReply = !string.IsNullOrWhiteSpace(values.GetValueOrDefault("in_reply_to_id"));
        if (mediaIds.Length > 0 && hasReply)
        {
            return MastodonErrors.Unprocessable("Replies can't have photos on Studiofed.");
        }

        if (mediaIds.Length > 0)
        {
            return !AppScopeFilter.Grants(HttpContext, AppScopes.WritePosts)
                ? AppScopeFilter.InsufficientScope(HttpContext, AppScopes.WritePosts)
                : await PostPhotosAsync(viewer, key, text, warning, mediaIds, values.GetValueOrDefault("visibility"), parameters.Flag("sensitive"), cancellationToken);
        }

        if (!hasReply)
        {
            return MastodonErrors.Unprocessable("Studiofed posts are photos: add at least one.");
        }

        if (!AppScopeFilter.Grants(HttpContext, AppScopes.WriteComments))
        {
            return AppScopeFilter.InsufficientScope(HttpContext, AppScopes.WriteComments);
        }

        if (await submissionKeys.FindAsync(viewer.Id, key, cancellationToken) is { } made)
        {
            return await AlreadyMadeAsync(made, viewer, cancellationToken);
        }

        if (!Guid.TryParse(values.GetValueOrDefault("in_reply_to_id"), out var replyTo))
        {
            return MastodonErrors.NotFound();
        }

        if (text.Length == 0 || text.Length > PostLimits.MaxCommentLength)
        {
            return MastodonErrors.Unprocessable($"Validation failed: Text must be 1 to {PostLimits.MaxCommentLength} characters.");
        }

        if (warning?.Length > PostLimits.MaxContentWarningLength)
        {
            return MastodonErrors.Unprocessable($"Validation failed: Content warning must be at most {PostLimits.MaxContentWarningLength} characters.");
        }

        if (!TryVisibility(values.GetValueOrDefault("visibility"), out var replyVisibility))
        {
            return MastodonErrors.Unprocessable("Validation failed: Visibility must be public, unlisted, private or direct.");
        }

        var source = await lookup.FindStatusAsync(replyTo, viewer, remoteAllowed: true, cancellationToken);
        var post = source?.Post ?? source?.Comment?.Post;
        var remote = source?.RemotePost ?? (source?.Comment?.RemotePostId is { } remoteId
            ? await ApiRemotePostsController.VisibleTo(db, viewer.Id, followedOnly: false).FirstOrDefaultAsync(x => x.Id == remoteId, cancellationToken)
            : null);
        if (post is null && remote is null)
        {
            return MastodonErrors.NotFound();
        }

        var (added, earlier) = await submissionKeys.RunAsync(viewer.Id, key, saving => post is not null
            ? comments.AddAsync(Request, viewer, post, text, warning, replyVisibility, saving, cancellationToken)
            : comments.AddToRemoteAsync(Request, viewer, remote!, text, warning, replyVisibility, saving, cancellationToken));
        if (earlier is { } first)
        {
            return await AlreadyMadeAsync(first, viewer, cancellationToken);
        }

        var comment = await lookup.Comments().FirstAsync(x => x.Id == added!.Id, cancellationToken);
        return Ok(await entities.StatusAsync(Request, new StatusSource(Comment: comment), viewer.Id, cancellationToken));
    }

    // The answer to a repeated request: the status the first one made, or 404 if it has been deleted since.
    private async Task<IActionResult> AlreadyMadeAsync(Guid id, AuthUser viewer, CancellationToken cancellationToken)
    {
        if (await lookup.FindStatusAsync(id, viewer, remoteAllowed: true, cancellationToken) is not { } source)
        {
            return MastodonErrors.NotFound();
        }

        Response.Headers[SubmissionKeys.ReplayedHeader] = "true";
        return Ok(await entities.StatusAsync(Request, source, viewer.Id, cancellationToken));
    }

    private async Task<IActionResult> PostPhotosAsync(
        AuthUser viewer, string? key, string caption, string? warning, string[] mediaIds, string? visibility, bool? sensitive, CancellationToken cancellationToken)
    {
        // Before the photos are looked for: the first request has used them.
        if (await submissionKeys.FindAsync(viewer.Id, key, cancellationToken) is { } made)
        {
            return await AlreadyMadeAsync(made, viewer, cancellationToken);
        }

        if (caption.Length == 0)
        {
            return MastodonErrors.Unprocessable("Validation failed: Studiofed posts need a caption.");
        }

        if ((ApiImagesController.ValidateText(caption, null) ?? ApiImagesController.ValidateWarning(warning)) is { } textError)
        {
            return MastodonErrors.Unprocessable($"Validation failed: {textError}");
        }

        if (mediaIds.Length > postOptions.Value.MaxImagesPerPost)
        {
            return MastodonErrors.Unprocessable($"Validation failed: A post can hold at most {postOptions.Value.MaxImagesPerPost} images.");
        }

        if (!TryVisibility(visibility, out var asked))
        {
            return MastodonErrors.Unprocessable("Validation failed: Visibility must be public, unlisted, private or direct.");
        }

        PostVisibility? parsedVisibility = asked ?? PostVisibility.Public;

        var ids = mediaIds.Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty).ToList();
        var opened = ids.Contains(Guid.Empty) ? null : await uploads.OpenAsync(viewer.Id, ids, cancellationToken);
        if (opened is null)
        {
            // A request with the same key may have used them just now.
            if (await submissionKeys.FindAsync(viewer.Id, key, cancellationToken) is { } justMade)
            {
                return await AlreadyMadeAsync(justMade, viewer, cancellationToken);
            }

            return PhotosNotFound();
        }

        var taken = opened.Select(x => x.Media).ToList();
        ImagePost? created;
        Guid? earlier;
        try
        {
            (created, earlier) = await submissionKeys.RunAsync(viewer.Id, key, saving => posting.CreatePostAsync(
                Request,
                viewer.Username,
                caption,
                [.. opened.Select(x => x.Image)],
                parsedVisibility.Value,
                tags: null,
                // Left out, sensitive follows the author's "mark sensitive by default" setting, as on Mastodon.
                new PostSensitivity(sensitive ?? viewer.MarkSensitiveByDefault, warning),
                license: null,
                // The uploads are taken in the same save, so none is left counting towards how many the app can have waiting.
                id =>
                {
                    saving?.Invoke(id);
                    MediaUploads.Take(taken);
                },
                cancellationToken));
        }
        catch (UnreadableImageException ex)
        {
            return MastodonErrors.Unprocessable($"Validation failed: {ex.Message}");
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another post took them first.
            return PhotosNotFound();
        }

        if (earlier is { } first)
        {
            return await AlreadyMadeAsync(first, viewer, cancellationToken);
        }

        await uploads.RemoveTakenAsync(taken);
        var post = await images.FindAsync(created!.Id, cancellationToken) ?? created;
        return Ok(await entities.StatusAsync(Request, new StatusSource(post), viewer.Id, cancellationToken));
    }

    private static ObjectResult PhotosNotFound()
        => MastodonErrors.Unprocessable("Validation failed: Some of the photos weren't found. Upload them again.");

    /// <summary>
    /// Edits the caller's own post: its caption (<c>status</c>), content warning, sensitive flag and alt texts
    /// (<c>media_attributes</c>). Photos can't be added, removed or reordered, and visibility isn't changed, as on
    /// Mastodon. Tags given beside the caption on the website are kept; those written in it follow the new caption.
    /// </summary>
    [HttpPut("/api/v1/statuses/{id:guid}")]
    [AppScope(AppScopes.WritePosts)]
    public async Task<IActionResult> Edit(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var post = await images.FindAsync(id, cancellationToken);
        if (post is null || post.OwnerId != viewer.Id)
        {
            return await db.Comments.AnyAsync(x => x.Id == id && x.LocalUserId == viewer.Id, cancellationToken)
                ? MastodonErrors.Unprocessable("Comments can't be edited on Studiofed.")
                : MastodonErrors.NotFound();
        }

        var parameters = await MastodonParameters.ReadAsync(Request, cancellationToken);
        var caption = parameters.Values.GetValueOrDefault("status")?.Trim();
        var warning = parameters.Values.GetValueOrDefault("spoiler_text")?.Trim();
        if (caption is { Length: 0 })
        {
            return MastodonErrors.Unprocessable("Validation failed: Studiofed posts need a caption.");
        }

        if ((ApiImagesController.ValidateText(caption, null) ?? ApiImagesController.ValidateWarning(warning)) is { } textError)
        {
            return MastodonErrors.Unprocessable($"Validation failed: {textError}");
        }

        if (parameters.Values.GetValueOrDefault("media_ids") is { } mediaIds
            && !mediaIds.Split(' ', StringSplitOptions.RemoveEmptyEntries).Order().SequenceEqual(post.Media.Select(m => m.Id.ToString()).Order()))
        {
            return MastodonErrors.Unprocessable("Photos can't be added to or removed from a Studiofed post.");
        }

        var altTexts = new Dictionary<Guid, string>();
        foreach (var (mediaId, description) in parameters.MediaAttributes)
        {
            if (!Guid.TryParse(mediaId, out var parsed) || post.Media.All(m => m.Id != parsed))
            {
                return MastodonErrors.Unprocessable("Validation failed: media_attributes names a photo that isn't in the post.");
            }

            if (ApiImagesController.ValidateText(null, description) is { } altError)
            {
                return MastodonErrors.Unprocessable($"Validation failed: {altError}");
            }

            altTexts[parsed] = description?.Trim() ?? string.Empty;
        }

        // Tags written in the old caption go with it; tags given beside it stay.
        var written = PostTags.InText(post.Caption).Select(PostTags.Clean).ToHashSet();
        var edits = new PostEdits(
            Caption: caption,
            Tags: caption is null ? null : [.. post.Tags.Where(t => !written.Contains(PostTags.Clean(t)))],
            MediaAltTexts: altTexts.Count == 0 ? null : altTexts,
            Sensitive: parameters.Flag("sensitive"),
            ContentWarning: warning);
        await posting.UpdatePostAsync(Request, post, edits, cancellationToken);
        var edited = await images.FindAsync(id, cancellationToken);
        return Ok(await entities.StatusAsync(Request, new StatusSource(edited), viewer.Id, cancellationToken));
    }

    /// <summary>The caller's own post's or comment's text as written, for editing or deleting and redrafting.</summary>
    [HttpGet("/api/v1/statuses/{id:guid}/source")]
    public async Task<IActionResult> Source(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        var source = viewer is null ? null : await lookup.FindStatusAsync(id, viewer, remoteAllowed: false, cancellationToken);
        return source switch
        {
            { Post: { } post } when post.OwnerId == viewer!.Id => Ok(new { id = id.ToString(), text = post.Caption, spoiler_text = post.ContentWarning ?? string.Empty }),
            { Comment: { } comment } when comment.LocalUserId == viewer!.Id => Ok(new { id = id.ToString(), text = comment.Content, spoiler_text = comment.ContentWarning ?? string.Empty }),
            _ => MastodonErrors.NotFound()
        };
    }

    /// <summary>Earlier versions aren't kept, so a status's history is only its current version.</summary>
    [HttpGet("/api/v1/statuses/{id:guid}/history")]
    public async Task<IActionResult> History(Guid id, CancellationToken cancellationToken)
    {
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var source = await lookup.FindStatusAsync(id, viewer, remoteAllowed, cancellationToken);
        if (source is null)
        {
            return MastodonErrors.NotFound();
        }

        using var status = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(await entities.StatusAsync(Request, source, viewer?.Id, cancellationToken)));
        var root = status.RootElement;
        return Ok(new[]
        {
            new
            {
                content = root.GetProperty("content").Clone(),
                spoiler_text = root.GetProperty("spoiler_text").Clone(),
                sensitive = root.GetProperty("sensitive").Clone(),
                created_at = (root.GetProperty("edited_at").ValueKind == JsonValueKind.Null ? root.GetProperty("created_at") : root.GetProperty("edited_at")).Clone(),
                account = root.GetProperty("account").Clone(),
                media_attachments = root.GetProperty("media_attachments").Clone(),
                emojis = root.GetProperty("emojis").Clone()
            }
        });
    }

    /// <summary>
    /// Deletes the caller's own post or comment, or a comment on their post, and answers with it as it was. Deleting a
    /// post needs write:posts, a comment write:comments.
    /// </summary>
    [HttpDelete("/api/v1/statuses/{id:guid}")]
    [AppScope(AppScopes.WritePosts, AppScopes.WriteComments)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var source = await lookup.FindStatusAsync(id, viewer, remoteAllowed: true, cancellationToken, undoing: true);
        if (source?.Post is { } post && post.OwnerId == viewer.Id)
        {
            if (!AppScopeFilter.Grants(HttpContext, AppScopes.WritePosts))
            {
                return AppScopeFilter.InsufficientScope(HttpContext, AppScopes.WritePosts);
            }

            var deleted = await entities.StatusAsync(Request, source, viewer.Id, cancellationToken);
            await posting.DeletePostAsync(Request, post, cancellationToken);
            return Ok(deleted);
        }

        if (source?.Comment is { } comment && (comment.LocalUserId == viewer.Id || comment.Post?.OwnerId == viewer.Id))
        {
            if (!AppScopeFilter.Grants(HttpContext, AppScopes.WriteComments))
            {
                return AppScopeFilter.InsufficientScope(HttpContext, AppScopes.WriteComments);
            }

            var deleted = await entities.StatusAsync(Request, source, viewer.Id, cancellationToken);
            await comments.DeleteAsync(Request, comment, cancellationToken);
            return Ok(deleted);
        }

        return MastodonErrors.NotFound();
    }

    [HttpPost("/api/v1/statuses/{id:guid}/favourite")]
    [AppScope(AppScopes.WriteLikes)]
    public Task<IActionResult> Favourite(Guid id, CancellationToken cancellationToken) => SetLikeAsync(id, like: true, cancellationToken);

    [HttpPost("/api/v1/statuses/{id:guid}/unfavourite")]
    [AppScope(AppScopes.WriteLikes)]
    public Task<IActionResult> Unfavourite(Guid id, CancellationToken cancellationToken) => SetLikeAsync(id, like: false, cancellationToken);

    /// <summary>Boosts a public or unlisted post. Answers, as Mastodon does, with the reblog, the post inside it.</summary>
    [HttpPost("/api/v1/statuses/{id:guid}/reblog")]
    [AppScope(AppScopes.WriteBoosts)]
    public Task<IActionResult> Reblog(Guid id, CancellationToken cancellationToken) => SetBoostAsync(id, boost: true, cancellationToken);

    /// <summary>Undoes the caller's boost. Answers with the post.</summary>
    [HttpPost("/api/v1/statuses/{id:guid}/unreblog")]
    [AppScope(AppScopes.WriteBoosts)]
    public Task<IActionResult> Unreblog(Guid id, CancellationToken cancellationToken) => SetBoostAsync(id, boost: false, cancellationToken);

    /// <summary>
    /// Who liked the post. As on the website, only a post's owner sees who liked it; anyone else gets an empty list.
    /// </summary>
    [HttpGet("/api/v1/statuses/{id:guid}/favourited_by")]
    public async Task<IActionResult> FavouritedBy(Guid id, CancellationToken cancellationToken)
    {
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var source = await lookup.FindStatusAsync(id, viewer, remoteAllowed, cancellationToken);
        if (source is null)
        {
            return MastodonErrors.NotFound();
        }

        if (source.Post is not { } post || post.OwnerId != viewer?.Id)
        {
            return Ok(Array.Empty<object>());
        }

        var rows = await db.LikeActivities.AsNoTracking().Include(x => x.LocalUser).Where(x => x.PostId == post.Id)
            .OrderByDescending(x => x.CreatedUtc).Take(MastodonPage.MaxLimit * 2).ToListAsync(cancellationToken);
        return Ok(await entities.AccountsAsync(Request, [.. rows.Where(x => x.LocalUser is not null || !string.IsNullOrEmpty(x.RemoteActorId))
            .Select(x => x.LocalUser is { } user ? new AccountRef(user) : new AccountRef(Uri: x.RemoteActorId))], cancellationToken));
    }

    /// <summary>Who boosted the post: people here, and, for a post here, people elsewhere.</summary>
    [HttpGet("/api/v1/statuses/{id:guid}/reblogged_by")]
    public async Task<IActionResult> RebloggedBy(Guid id, CancellationToken cancellationToken)
    {
        var (remoteAllowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        var source = await lookup.FindStatusAsync(id, viewer, remoteAllowed, cancellationToken);
        if (source is null)
        {
            return MastodonErrors.NotFound();
        }

        var take = MastodonPage.MaxLimit * 2;
        List<AccountRef> accounts = source switch
        {
            { Post: { } post } => [.. (await db.AnnounceActivities.AsNoTracking().Include(x => x.LocalUser).Where(x => x.PostId == post.Id)
                    .OrderByDescending(x => x.CreatedUtc).Take(take).ToListAsync(cancellationToken))
                .Where(x => x.LocalUser is not null || !string.IsNullOrEmpty(x.RemoteActorId))
                .Select(x => x.LocalUser is { } user ? new AccountRef(user) : new AccountRef(Uri: x.RemoteActorId))],
            { RemotePost: { } remote } => [.. (await db.RemotePostBoosts.AsNoTracking().Include(x => x.LocalUser).Where(x => x.RemotePostId == remote.Id)
                    .OrderByDescending(x => x.CreatedUtc).Take(take).ToListAsync(cancellationToken))
                .Select(x => new AccountRef(x.LocalUser))],
            _ => []
        };
        return Ok(await entities.AccountsAsync(Request, accounts, cancellationToken));
    }

    /// <summary>The posts the caller liked, here and elsewhere, most recently liked first.</summary>
    [HttpGet("/api/v1/favourites")]
    public async Task<IActionResult> Favourites(CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var localRows = db.LikeActivities.AsNoTracking().Where(x => x.LocalUserId == viewer.Id);
        var remoteRows = db.RemotePostLikes.AsNoTracking().Where(x => x.LocalUserId == viewer.Id);
        var page = await MastodonPage.ReadAsync(
            Request,
            async x => await localRows.Where(r => r.Id == x).Select(r => (DateTimeOffset?)r.CreatedUtc).FirstOrDefaultAsync(cancellationToken)
                       ?? await remoteRows.Where(r => r.Id == x).Select(r => (DateTimeOffset?)r.CreatedUtc).FirstOrDefaultAsync(cancellationToken));
        if (page.Before is { } before)
        {
            localRows = localRows.Where(x => x.CreatedUtc < before);
            remoteRows = remoteRows.Where(x => x.CreatedUtc < before);
        }

        var local = await localRows.OrderByDescending(x => x.CreatedUtc).Take(page.Limit).Select(x => new { x.Id, x.PostId, x.CreatedUtc }).ToListAsync(cancellationToken);
        var remote = await remoteRows.OrderByDescending(x => x.CreatedUtc).Take(page.Limit).Select(x => new { x.Id, PostId = x.RemotePostId, x.CreatedUtc }).ToListAsync(cancellationToken);
        var liked = page.Newer(local.Concat(remote).OrderByDescending(x => x.CreatedUtc).Take(page.Limit), x => x.CreatedUtc).ToList();

        // Posts the caller can no longer see are left out.
        var found = new List<(Guid LikeId, StatusSource Source)>();
        foreach (var like in liked)
        {
            if (await lookup.FindStatusAsync(like.PostId, viewer, remoteAllowed: true, cancellationToken) is { } source)
            {
                found.Add((like.Id, source));
            }
        }

        MastodonPage.SetLink(Request, urls, [.. liked.Select(x => x.Id.ToString())]);
        return Ok(await entities.StatusesAsync(Request, [.. found.Select(x => x.Source)], viewer.Id, cancellationToken));
    }

    private async Task<IActionResult> SetLikeAsync(Guid id, bool like, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var source = await lookup.FindStatusAsync(id, viewer, remoteAllowed: true, cancellationToken, undoing: !like);
        if (source is null)
        {
            return MastodonErrors.NotFound();
        }

        if (source.Comment is not null)
        {
            return MastodonErrors.Unprocessable("Comments can't be favourited on Studiofed.");
        }

        if (source.Post is { } post)
        {
            _ = like ? await likes.LikeAsync(post.Id, viewer.Id, cancellationToken) : await likes.UnlikeAsync(post.Id, viewer.Id, cancellationToken);
        }
        else
        {
            _ = like ? await likes.LikeRemoteAsync(Request, viewer, source.RemotePost!, cancellationToken) : await likes.UnlikeRemoteAsync(Request, viewer, source.RemotePost!, cancellationToken);
        }

        return Ok(await entities.StatusAsync(Request, source, viewer.Id, cancellationToken));
    }

    private async Task<IActionResult> SetBoostAsync(Guid id, bool boost, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (viewer is null)
        {
            return MastodonErrors.Unauthorized();
        }

        var source = await lookup.FindStatusAsync(id, viewer, remoteAllowed: true, cancellationToken, undoing: !boost);
        if (source is null)
        {
            return MastodonErrors.NotFound();
        }

        if (source.Comment is not null)
        {
            return MastodonErrors.Unprocessable("Comments can't be reblogged on Studiofed.");
        }

        // As on Mastodon, only public and unlisted posts can be boosted, but a boost can always be undone.
        var boostable = source.Post?.Visibility.IsLinkReadable() ?? source.RemotePost!.Visibility != RemotePostVisibility.FollowersOnly;
        if (boost && !boostable)
        {
            return MastodonErrors.Unprocessable("Only public and unlisted posts can be reblogged.");
        }

        if (source.Post is { } post)
        {
            _ = boost ? await boosts.BoostAsync(Request, viewer, post, cancellationToken) : await boosts.UnboostAsync(Request, viewer, post, cancellationToken);
        }
        else
        {
            _ = boost ? await boosts.BoostRemoteAsync(Request, viewer, source.RemotePost!, cancellationToken) : await boosts.UnboostRemoteAsync(Request, viewer, source.RemotePost!, cancellationToken);
        }

        if (!boost)
        {
            return Ok(await entities.StatusAsync(Request, source, viewer.Id, cancellationToken));
        }

        var row = source.Post is not null
            ? await db.AnnounceActivities.AsNoTracking().Where(x => x.PostId == id && x.LocalUserId == viewer.Id).Select(x => new { x.Id, x.CreatedUtc, x.ActivityId }).FirstAsync(cancellationToken)
            : await db.RemotePostBoosts.AsNoTracking().Where(x => x.RemotePostId == id && x.LocalUserId == viewer.Id).Select(x => new { x.Id, x.CreatedUtc, x.ActivityId }).FirstAsync(cancellationToken);
        var booster = await db.LocalUsers.AsNoTracking().FirstAsync(x => x.Id == viewer.Id, cancellationToken);
        return Ok(await entities.StatusAsync(Request, source with { Reblog = new StatusReblog(row.Id, row.CreatedUtc, row.ActivityId, Local: booster) }, viewer.Id, cancellationToken));
    }

    // Mastodon's visibility names: private is followers-only here, direct is private. Null when none was given.
    private static bool TryVisibility(string? value, out PostVisibility? visibility)
    {
        visibility = value switch
        {
            "public" => PostVisibility.Public,
            "unlisted" => PostVisibility.Unlisted,
            "private" => PostVisibility.FollowersOnly,
            "direct" => PostVisibility.Private,
            _ => null
        };
        return visibility is not null || string.IsNullOrEmpty(value);
    }
}
