using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Controllers;

[AppScopes(Read = AppScopes.Read, Write = AppScopes.WritePosts)]
[ApiController]
[Route("api/images")]
public sealed class ApiImagesController : ControllerBase
{
    private readonly IImageRepository _imageRepository;
    private readonly IImagePostingService _imagePostingService;
    private readonly ILikes _likes;
    private readonly ILocalBoosts _boosts;
    private readonly IAnnounceActivityRepository _announceActivityRepository;
    private readonly IAuthService _authService;
    private readonly IFollows _follows;
    private readonly PostOptions _postOptions;
    private readonly SubmissionKeys _submissionKeys;
    private readonly IImageProcessor? _imageProcessor;

    public ApiImagesController(
        IImageRepository imageRepository,
        IImagePostingService imagePostingService,
        ILikes likes,
        IAnnounceActivityRepository announceActivityRepository,
        IAuthService authService,
        IFollows follows,
        IOptions<PostOptions> postOptions,
        ILocalBoosts boosts,
        SubmissionKeys submissionKeys,
        IImageProcessor? imageProcessor = null)
    {
        _imageProcessor = imageProcessor;
        _submissionKeys = submissionKeys;
        _boosts = boosts;
        _follows = follows;
        _postOptions = postOptions.Value;
        _imageRepository = imageRepository;
        _imagePostingService = imagePostingService;
        _likes = likes;
        _announceActivityRepository = announceActivityRepository;
        _authService = authService;
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int limit = 50, [FromQuery] string? tag = null, [FromQuery] DateTimeOffset? before = null, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        var (posts, next) = NextPage.Of(limit, p => p.Id, p => p.CreatedUtc, await _imageRepository.ListPublicAsync(limit + 1, tag, before, cancellationToken));
        NextPage.SetLink(Request, next);
        return Ok(await ToResponsesAsync(posts, await GetViewerAsync(cancellationToken), cancellationToken));
    }

    /// <summary>
    /// What a new post may hold, for the upload form. An app that may post can read it without the read scope, and
    /// one that may read still can.
    /// </summary>
    [HttpGet("limits")]
    [AppScope(AppScopes.Read, AppScopes.WritePosts)]
    public IActionResult Limits() => Ok(new
    {
        _postOptions.MaxImagesPerPost,
        _postOptions.MaxFileBytes,
        PostLimits.MaxCaptionLength,
        PostLimits.MaxAltTextLength
    });

    /// <summary>
    /// One post. An app that may post but not read can still read back its user's own posts, as clients do after
    /// posting; anyone else's needs the read scope.
    /// </summary>
    [HttpGet("{id:guid}")]
    [AppScope(AppScopes.Read, AppScopes.WritePosts)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken)
    {
        var post = await _imageRepository.FindAsync(id, cancellationToken);
        if (post is null)
        {
            return NotFound();
        }

        var viewer = await GetViewerAsync(cancellationToken);
        if (!AppScopeFilter.Grants(HttpContext, AppScopes.Read) && post.OwnerId != viewer?.Id)
        {
            return AppScopeFilter.InsufficientScope(HttpContext, AppScopes.Read);
        }

        if (!post.Visibility.IsLinkReadable()
            && !post.Visibility.CanOpen(await _follows.AudienceAsync(post.OwnerId, viewer?.Id, cancellationToken)))
        {
            return NotFound();
        }

        return Ok(await ToResponseAsync(post, viewer, cancellationToken));
    }

    /// <summary>
    /// Creates a post from one or more images. Send them as repeated <c>files</c> parts in display order (the first
    /// is the cover), with an <c>altTexts</c> part for each, in the same order. A single <c>file</c> with
    /// <c>altText</c> also works. The caption may be left out. Width, height and blurHash only apply to a single image.
    /// Answers 201 with the post, as GET /api/images/{id} gives it. Sent again with the same Idempotency-Key header, it
    /// answers with the post already made, or 410 if that has been deleted (see <see cref="SubmissionKeys"/>).
    /// </summary>
    [HttpPost]
    [TypeFilter<UploadLimitFilter>]
    [RequestSizeLimit(PostOptions.MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = PostOptions.MaxRequestBytes)]
    public async Task<IActionResult> Upload(
        [FromForm] string? caption,
        [FromForm] IFormFile? file,
        [FromForm] List<IFormFile>? files,
        [FromForm] string? altText,
        [FromForm] string[]? altTexts,
        [FromForm] int? width,
        [FromForm] int? height,
        [FromForm] string? blurHash,
        [FromForm] string? visibility,
        [FromForm] string[]? tags,
        [FromForm] bool? sensitive,
        [FromForm] string? contentWarning,
        [FromForm] string? license,
        CancellationToken cancellationToken)
    {
        var authUser = await GetViewerAsync(cancellationToken);
        if (authUser is null)
        {
            return Unauthorized(ApiErrors.Unauthenticated);
        }

        var (key, keyError) = SubmissionKeys.Read(Request);
        if (keyError is not null)
        {
            return ValidationProblem(keyError);
        }

        if (await _submissionKeys.FindAsync(authUser.Id, key, cancellationToken) is { } made)
        {
            return await AlreadyMadeAsync(made, authUser, cancellationToken);
        }

        var uploads = new List<IFormFile>();
        if (file is not null)
        {
            uploads.Add(file);
        }

        uploads.AddRange(files ?? []);

        caption = caption?.Trim() ?? string.Empty;
        if (uploads.Count == 0 || uploads.Any(x => x.Length <= 0))
        {
            return ValidationProblem("At least one non-empty file is required.");
        }

        if (uploads.Count > _postOptions.MaxImagesPerPost)
        {
            return ValidationProblem($"A post can hold at most {_postOptions.MaxImagesPerPost} images.");
        }

        if (uploads.FirstOrDefault(x => x.Length > _postOptions.MaxFileBytes) is { } tooLarge)
        {
            return ValidationProblem($"{tooLarge.FileName} is larger than {_postOptions.MaxFileBytes / 1_000_000} MB.");
        }

        // What each file is, from its bytes: anything that isn't a web image is refused, whatever it claimed to be.
        // HEIC (iPhone photos) and TIFF are converted to JPEG, and the JPEG is what's kept and federated.
        var contentTypes = new List<string?>(uploads.Count);
        for (var i = 0; i < uploads.Count; i++)
        {
            var (prepared, detected, error) = await PrepareImageAsync(uploads[i], _imageProcessor, _postOptions, cancellationToken);
            if (error is not null)
            {
                return ValidationProblem(error);
            }

            uploads[i] = prepared!;
            contentTypes.Add(detected);
        }

        // altTexts line up with the files; a lone altText is the first image's.
        string?[] alts = altTexts is { Length: > 0 } ? [.. altTexts] : [altText];
        if (alts.Length > uploads.Count)
        {
            return ValidationProblem("There are more altTexts than files.");
        }

        if (ValidateText(caption, null) is { } captionError)
        {
            return ValidationProblem(captionError);
        }

        if (alts.Select(a => ValidateText(null, a)).FirstOrDefault(e => e is not null) is { } altError)
        {
            return ValidationProblem(altError);
        }

        if (!PostVisibilityParser.TryParse(visibility, out var parsedVisibility))
        {
            return ValidationProblem("visibility must be one of: Public, Unlisted, Followers, Private.");
        }

        if (ValidateWarning(contentWarning) is { } warningError)
        {
            return ValidationProblem(warningError);
        }

        if (!PhotoLicenses.TryParse(license, out var parsedLicense))
        {
            return ValidationProblem(LicenseError);
        }

        var single = uploads.Count == 1;
        var media = uploads
            .Select((upload, i) => new NewMedia(
                upload,
                i < alts.Length ? alts[i] : null,
                single ? width : null,
                single ? height : null,
                single ? blurHash : null,
                contentTypes[i]))
            .ToList();

        ImagePost? post;
        Guid? earlier;
        try
        {
            (post, earlier) = await _submissionKeys.RunAsync(authUser.Id, key, saving => _imagePostingService.CreatePostAsync(
                Request,
                authUser.Username,
                caption.Trim(),
                media,
                parsedVisibility,
                tags,
                // Left out, sensitive follows the author's "mark sensitive by default" setting, as on Mastodon.
                new PostSensitivity(sensitive ?? authUser.MarkSensitiveByDefault, contentWarning),
                // Left out, the licence is the author's default.
                parsedLicense,
                saving,
                cancellationToken));
        }
        catch (UnreadableImageException ex)
        {
            return ValidationProblem(ex.Message);
        }

        if (earlier is { } first)
        {
            return await AlreadyMadeAsync(first, authUser, cancellationToken);
        }

        // The post as GET answers it, so a client needs no second request (nor the read scope) to show what it made.
        return CreatedAtAction(nameof(GetById), new { id = post!.Id }, await ToResponseAsync(post, authUser, cancellationToken));
    }

    // The answer to a repeated upload: the post the first one made, as it was answered then.
    private async Task<IActionResult> AlreadyMadeAsync(Guid id, AuthUser author, CancellationToken cancellationToken)
    {
        if (await _imageRepository.FindAsync(id, cancellationToken) is not { } post)
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = "This was already published, and has since been deleted." });
        }

        Response.Headers[SubmissionKeys.ReplayedHeader] = "true";
        return CreatedAtAction(nameof(GetById), new { id = post.Id }, await ToResponseAsync(post, author, cancellationToken));
    }

    /// <summary>
    /// Checks an uploaded image by its bytes, whatever it claimed to be: anything that isn't a web image is refused.
    /// HEIC (iPhone photos) and TIFF are converted to JPEG, and the JPEG is what's kept and federated. Answers the
    /// file to store and its content type (null without an image processor), or why it was refused.
    /// </summary>
    internal static async Task<(IFormFile? File, string? ContentType, string? Error)> PrepareImageAsync(
        IFormFile upload, IImageProcessor? imageProcessor, PostOptions postOptions, CancellationToken cancellationToken)
    {
        if (upload.Length > postOptions.MaxFileBytes)
        {
            return (null, null, $"{upload.FileName} is larger than {postOptions.MaxFileBytes / 1_000_000} MB.");
        }

        if (imageProcessor is null)
        {
            return (upload, null, null);
        }

        string? detected;
        await using (var header = upload.OpenReadStream())
        {
            detected = imageProcessor.DetectContentType(header);
        }

        if (detected is not null)
        {
            await using var header = upload.OpenReadStream();
            if (ImageSizes.Problem(imageProcessor, header, postOptions, toJpeg: ImageFormats.Convertible.Contains(detected)) is { } problem)
            {
                return (null, null, $"{upload.FileName} {problem}.");
            }
        }

        if (detected is not null && ImageFormats.Convertible.Contains(detected))
        {
            if (await ConvertToJpegAsync(imageProcessor, upload, cancellationToken) is not { } converted)
            {
                return (null, null, $"{upload.FileName} couldn't be converted to JPEG.");
            }

            if (converted.Length > postOptions.MaxFileBytes)
            {
                return (null, null, $"{upload.FileName} is larger than {postOptions.MaxFileBytes / 1_000_000} MB once converted to JPEG.");
            }

            upload = converted;
            detected = "image/jpeg";
        }

        return detected is null || !ImageFormats.Web.Contains(detected)
            ? (null, null, $"{upload.FileName} isn't a JPEG, PNG, GIF, WebP, AVIF, HEIC or TIFF image.")
            : (upload, detected, null);
    }

    // The JPEG stands in for the upload, under the same name with a .jpg extension. Null when it can't be decoded.
    private static async Task<IFormFile?> ConvertToJpegAsync(IImageProcessor imageProcessor, IFormFile upload, CancellationToken cancellationToken)
    {
        // The file is only read into memory once it's this one's turn.
        await using var header = upload.OpenReadStream();
        using var turn = await LargeImages.EnterAsync(imageProcessor, header, LargeImages.RequestPatience, cancellationToken, toJpeg: true);
        using var buffer = new MemoryStream();
        await upload.CopyToAsync(buffer, cancellationToken);
        if (imageProcessor.ConvertToJpeg(buffer.ToArray()) is not { } jpeg)
        {
            return null;
        }

        return new FormFile(new MemoryStream(jpeg), 0, jpeg.Length, upload.Name, Path.ChangeExtension(upload.FileName, ".jpg"))
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/jpeg"
        };
    }

    /// <summary>Edits the caption, alt text, tags, visibility, sensitive flag or content warning of the caller's own post.</summary>
    [HttpPatch("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdatePostRequest body, CancellationToken cancellationToken)
    {
        var (post, denied) = await FindOwnPostAsync(id, cancellationToken);
        if (denied is not null)
        {
            return denied;
        }

        if (ValidateText(body.Caption, body.AltText) is { } textError)
        {
            return ValidationProblem(textError);
        }

        if (body.Media?.Select(m => ValidateText(null, m.AltText)).FirstOrDefault(e => e is not null) is { } mediaAltError)
        {
            return ValidationProblem(mediaAltError);
        }

        if (ValidateWarning(body.ContentWarning) is { } warningError)
        {
            return ValidationProblem(warningError);
        }

        if (!PhotoLicenses.TryParse(body.License, out var license))
        {
            return ValidationProblem(LicenseError);
        }

        if (body.Media?.FirstOrDefault(m => post!.Media.All(x => x.Id != m.Id)) is { } unknown)
        {
            return ValidationProblem($"Image {unknown.Id} is not part of this post.");
        }

        PostVisibility? visibility = null;
        if (body.Visibility is not null)
        {
            if (string.IsNullOrWhiteSpace(body.Visibility) || !PostVisibilityParser.TryParse(body.Visibility, out var parsed))
            {
                return ValidationProblem("visibility must be one of: Public, Unlisted, Followers, Private.");
            }

            visibility = parsed;
        }

        var updated = await _imagePostingService.UpdatePostAsync(
            Request,
            post!,
            new PostEdits(
                body.Caption,
                body.AltText,
                body.Tags,
                visibility,
                body.Media?.ToDictionary(m => m.Id, m => m.AltText ?? string.Empty),
                body.Sensitive,
                body.ContentWarning,
                license),
            cancellationToken);
        return updated is null ? NotFound() : Ok(await ToResponseAsync(updated, await GetViewerAsync(cancellationToken), cancellationToken));
    }

    /// <summary>Deletes the caller's own post, its stored images and its likes, shares and comments.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var (post, denied) = await FindOwnPostAsync(id, cancellationToken);
        if (denied is not null)
        {
            return denied;
        }

        await _imagePostingService.DeletePostAsync(Request, post!, cancellationToken);
        return NoContent();
    }

    /// <summary>Previous (newer) and next (older) posts in the same author's stream, for stepping through a gallery.</summary>
    [HttpGet("{id:guid}/adjacent")]
    public async Task<IActionResult> Adjacent(Guid id, CancellationToken cancellationToken)
    {
        var post = await _imageRepository.FindAsync(id, cancellationToken);
        if (post is null)
        {
            return NotFound();
        }

        var viewer = await GetViewerAsync(cancellationToken);
        var audience = await _follows.AudienceAsync(post.OwnerId, viewer?.Id, cancellationToken);
        if (!post.Visibility.CanOpen(audience))
        {
            return NotFound();
        }

        var (previousId, nextId) = await _imageRepository.FindAdjacentForOwnerAsync(post, audience, cancellationToken);
        return Ok(new { previousId, nextId });
    }

    [HttpGet("/api/tags/trending")]
    public async Task<IActionResult> TrendingTags([FromQuery] int limit = 10, [FromQuery] int days = 30, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        days = Math.Clamp(days, 1, 365);
        var tags = await _imageRepository.ListTrendingTagsAsync(DateTimeOffset.UtcNow.AddDays(-days), limit, cancellationToken);
        return Ok(tags.Select(x => new { tag = x.Tag, count = x.Count }));
    }

    /// <summary>
    /// A user's posts, newest first. With <c>boosts=true</c> their boosts are mixed in, placed by when they were
    /// boosted, each with <c>boostedBy</c> and <c>boostedUtc</c>. The Link header has the next page's address.
    /// </summary>
    [HttpGet("user/{username}")]
    public async Task<IActionResult> ListForUser(string username, [FromQuery] int limit = 50, [FromQuery] DateTimeOffset? before = null, [FromQuery] bool boosts = false, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        var viewer = await GetViewerAsync(cancellationToken);
        var audience = await _follows.AudienceAsync(username, viewer, cancellationToken);

        var posts = await _imageRepository.ListForUserAsync(username, limit + 1, audience, before, cancellationToken);
        if (!boosts)
        {
            var (own, more) = NextPage.Of(limit, p => p.Id, p => p.CreatedUtc, posts);
            NextPage.SetLink(Request, more);
            return Ok(await ToResponsesAsync(own, viewer, cancellationToken));
        }

        var boosted = await _boosts.ListForUserAsync(username, before, limit + 1, cancellationToken);
        var localIds = posts.Select(p => p.Id).Concat(boosted.Where(b => b.Post is not null).Select(b => b.PostId)).Distinct().ToList();
        var remoteIds = boosted.Where(b => b.RemotePost is not null).Select(b => b.PostId).Distinct().ToList();
        var likes = await _likes.ForPostsAsync(localIds, viewer?.Id, cancellationToken);
        var remoteLikes = await _likes.ForRemotePostsAsync(remoteIds, viewer?.Id, cancellationToken);
        var boostStats = await _boosts.ForPostsAsync(localIds, viewer?.Id, cancellationToken);
        var remoteBoostStats = await _boosts.ForRemotePostsAsync(remoteIds, viewer?.Id, cancellationToken);
        var domain = Watermarks.HandleDomain(Request);

        // A post they boosted shows once, at its newest place.
        var (page, next) = NextPage.Of<(Guid Key, DateTimeOffset At, object Response)>(
            limit,
            x => x.Key,
            x => x.At,
            [.. posts.Select(p => (p.Id, p.CreatedUtc, ToResponse(p, likes.GetValueOrDefault(p.Id), domain, boostStats.GetValueOrDefault(p.Id))))],
            [.. boosted.Select(b => (b.PostId, b.BoostedUtc, b.Post is null
                ? BoostedBy.ToResponse(b, remoteLikes.GetValueOrDefault(b.PostId), remoteBoostStats.GetValueOrDefault(b.PostId), domain)
                : BoostedBy.ToResponse(b, likes.GetValueOrDefault(b.PostId), boostStats.GetValueOrDefault(b.PostId), domain)))]);
        NextPage.SetLink(Request, next);
        return Ok(page.Select(x => x.Response));
    }

    /// <summary>
    /// Boosts a public or unlisted post (the caller's own too) to the caller's followers. Boosting twice keeps one
    /// boost; to boost again, unboost first.
    /// </summary>
    [HttpPost("{id:guid}/boost")]
    [AppScope(AppScopes.WriteBoosts)]
    public Task<IActionResult> Boost(Guid id, CancellationToken cancellationToken) => SetBoostAsync(id, boost: true, cancellationToken);

    /// <summary>Removes the caller's boost and sends an Undo of it to their followers.</summary>
    [HttpDelete("{id:guid}/boost")]
    [AppScope(AppScopes.WriteBoosts)]
    public Task<IActionResult> Unboost(Guid id, CancellationToken cancellationToken) => SetBoostAsync(id, boost: false, cancellationToken);

    /// <summary>Likes a post the caller can see. Liking twice keeps one like; nothing is sent to other servers.</summary>
    [HttpPost("{id:guid}/like")]
    [AppScope(AppScopes.WriteLikes)]
    public Task<IActionResult> Like(Guid id, CancellationToken cancellationToken) => SetLikeAsync(id, like: true, cancellationToken);

    [HttpDelete("{id:guid}/like")]
    [AppScope(AppScopes.WriteLikes)]
    public Task<IActionResult> Unlike(Guid id, CancellationToken cancellationToken) => SetLikeAsync(id, like: false, cancellationToken);

    /// <summary>Who liked the caller's own post, people here and elsewhere, newest first.</summary>
    [HttpGet("/api/posts/{id:guid}/likes")]
    public async Task<IActionResult> PostLikes(Guid id, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        var (_, denied) = await FindOwnPostAsync(id, cancellationToken);
        if (denied is not null)
        {
            return denied;
        }

        var likers = await _likes.ListLikersAsync(Request, id, Math.Clamp(limit, 1, 500), cancellationToken);
        return Ok(likers.Select(x => new
        {
            kind = x.Account.IsRemote ? "remote" : "local",
            x.Account.Handle,
            x.Account.Username,
            x.Account.DisplayName,
            emojis = x.Account.Emojis ?? [],
            x.Account.AvatarUrl,
            x.Account.ProfileUrl,
            x.LikedUtc
        }));
    }

    /// <summary>Who boosted a post, for anyone who can see it, as on Mastodon.</summary>
    [HttpGet("/api/posts/{id:guid}/shares")]
    public async Task<IActionResult> PostShares(Guid id, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        var viewer = await GetViewerAsync(cancellationToken);
        var post = await _imageRepository.FindAsync(id, cancellationToken);
        if (post is null || !post.Visibility.CanOpen(await _follows.AudienceAsync(post.OwnerId, viewer?.Id, cancellationToken)))
        {
            return NotFound();
        }

        var shares = await _announceActivityRepository.GetByPostAsync(id, Math.Clamp(limit, 1, 500), cancellationToken);
        // username is set for a boost by someone here, remoteActorId for one from elsewhere.
        return Ok(shares.Select(x => new { x.ActivityId, x.RemoteActorId, username = x.LocalUser?.Username, x.Content, x.CreatedUtc }));
    }

    private Task<AuthUser?> GetViewerAsync(CancellationToken cancellationToken)
        => _authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);

    private async Task<IActionResult> SetLikeAsync(Guid id, bool like, CancellationToken cancellationToken)
    {
        var viewer = await GetViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized(ApiErrors.Unauthenticated);
        }

        var post = await _imageRepository.FindAsync(id, cancellationToken);
        if (post is null || !post.Visibility.CanOpen(await _follows.AudienceAsync(post.OwnerId, viewer.Id, cancellationToken)))
        {
            return NotFound();
        }

        var stats = like
            ? await _likes.LikeAsync(id, viewer.Id, cancellationToken)
            : await _likes.UnlikeAsync(id, viewer.Id, cancellationToken);
        return Ok(new { likeCount = stats.Count, likedByMe = stats.LikedByMe });
    }

    private async Task<IActionResult> SetBoostAsync(Guid id, bool boost, CancellationToken cancellationToken)
    {
        var viewer = await GetViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized(ApiErrors.Unauthenticated);
        }

        var post = await _imageRepository.FindAsync(id, cancellationToken);
        if (post is null || !post.Visibility.CanOpen(await _follows.AudienceAsync(post.OwnerId, viewer.Id, cancellationToken)))
        {
            return NotFound();
        }

        // As on Mastodon, followers-only and private posts can't be boosted, but a boost can always be undone.
        if (boost && !post.Visibility.IsLinkReadable())
        {
            return UnprocessableEntity(ApiErrors.NotBoostable);
        }

        var stats = boost
            ? await _boosts.BoostAsync(Request, viewer, post, cancellationToken)
            : await _boosts.UnboostAsync(Request, viewer, post, cancellationToken);
        return Ok(new { boostCount = stats.Count, boostedByMe = stats.BoostedByMe });
    }

    private async Task<object> ToResponseAsync(ImagePost post, AuthUser? viewer, CancellationToken cancellationToken)
    {
        var likes = await _likes.ForPostsAsync([post.Id], viewer?.Id, cancellationToken);
        var boosts = await _boosts.ForPostsAsync([post.Id], viewer?.Id, cancellationToken);
        bool? federated = post.OwnerId == viewer?.Id ? await _imagePostingService.IsFederatedAsync(post, cancellationToken) : null;
        return ToResponse(post, likes.GetValueOrDefault(post.Id), Watermarks.HandleDomain(Request), boosts.GetValueOrDefault(post.Id), federated: federated);
    }

    private async Task<List<object>> ToResponsesAsync(IReadOnlyList<ImagePost> posts, AuthUser? viewer, CancellationToken cancellationToken)
    {
        var likes = await _likes.ForPostsAsync([.. posts.Select(p => p.Id)], viewer?.Id, cancellationToken);
        var boosts = await _boosts.ForPostsAsync([.. posts.Select(p => p.Id)], viewer?.Id, cancellationToken);
        var domain = Watermarks.HandleDomain(Request);
        return [.. posts.Select(p => ToResponse(p, likes.GetValueOrDefault(p.Id), domain, boosts.GetValueOrDefault(p.Id)))];
    }

    // Someone else's post is reported as missing, so its existence isn't revealed.
    private async Task<(ImagePost? Post, IActionResult? Denied)> FindOwnPostAsync(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await GetViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return (null, Unauthorized(ApiErrors.Unauthenticated));
        }

        var post = await _imageRepository.FindAsync(id, cancellationToken);
        return post is null || post.OwnerId != viewer.Id ? (null, NotFound()) : (post, null);
    }

    internal static string? ValidateText(string? caption, string? altText)
    {
        if (caption?.Trim().Length > PostLimits.MaxCaptionLength)
        {
            return $"caption must be at most {PostLimits.MaxCaptionLength} characters.";
        }

        return altText?.Trim().Length > PostLimits.MaxAltTextLength
            ? $"altText must be at most {PostLimits.MaxAltTextLength} characters."
            : null;
    }

    private static readonly string LicenseError = $"license must be one of: {string.Join(", ", PhotoLicenses.All.Select(x => x.Code))}.";

    internal static string? ValidateWarning(string? contentWarning)
        => contentWarning?.Trim().Length > PostLimits.MaxContentWarningLength
            ? $"contentWarning must be at most {PostLimits.MaxContentWarningLength} characters."
            : null;

    // The top-level altText, size, blurHash, exif and mediaUrl describe the cover (first image); media lists every
    // image in order. likeCount counts likes from here and elsewhere; likedByMe is the viewer's own; boostCount and
    // boostedByMe are the same for boosts. In a feed or profile, a post there because someone boosted it has boostedBy
    // and boostedUtc. Image URLs carry the watermark's tag (?v=), so browsers fetch afresh when the licence or
    // watermark changes. license is the licence's code, name and link. federated is only given to the owner, for a single
    // post: whether another server has been sent it, so that restricting it can't be fully undone.
    // In @studiofed/client it's LocalPost, in types.ts.
    internal static object ToResponse(ImagePost post, LikeStats likes, string handleDomain, BoostStats boosts = default, BoostedBy? boost = null, bool? federated = null)
    {
        var cover = post.Cover;
        var watermark = Watermarks.For(post, post.Owner, handleDomain);
        var license = post.License.Info();
        return new
        {
            post.Id,
            username = post.Owner?.Username,
            avatarUrl = post.Owner is null ? null : MediaUrls.ResolveAvatarUrl(post.Owner.Username, post.Owner.IconUrl),
            displayName = post.Owner is null ? null : string.IsNullOrWhiteSpace(post.Owner.DisplayName) ? post.Owner.Username : post.Owner.DisplayName,
            post.Caption,
            altText = cover?.AltText,
            visibility = post.Visibility.ToString(),
            post.Sensitive,
            post.ContentWarning,
            // The custom emoji in the caption, warning and author's name.
            emojis = EmojiView.From(post.Emojis, post.Owner?.Emojis),
            license = new { license.Code, license.Name, license.Label, license.Url },
            post.Tags,
            post.CreatedUtc,
            width = cover?.Width,
            height = cover?.Height,
            blurHash = cover?.BlurHash,
            animated = cover?.Animated ?? false,
            post.UpdatedUtc,
            exif = Exif(cover),
            mediaUrl = Watermarks.Versioned(MediaUrls.Post(post.Id), watermark),
            mediaCount = post.Media.Count,
            likeCount = likes.Count,
            likedByMe = likes.LikedByMe,
            boostCount = boosts.Count,
            boostedByMe = boosts.BoostedByMe,
            boostedBy = boost?.Account(),
            boostedUtc = boost?.BoostedUtc,
            federated,
            media = post.Ordered.Select(m => new
            {
                m.Id,
                url = Watermarks.Versioned(MediaUrls.PostMedia(post.Id, m.Id), watermark),
                m.Width,
                m.Height,
                m.BlurHash,
                m.AltText,
                m.Animated,
                exif = Exif(m)
            }).ToList()
        };
    }

    private static PhotoExif? Exif(PostMedia? media) => media?.Exif is { } exif && exif.HasValues() ? exif : null;
}
