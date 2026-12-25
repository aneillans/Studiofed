using Studiofed.Web.Middleware;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Controllers;

/// <summary>
/// A new comment, with an optional content warning shown in its place until a viewer opens it, and who can read it:
/// public, unlisted, followers (the commenter's) or private (only the post's author and the people it mentions).
/// Left out, it's as visible as the post; it's never wider than the post.
/// </summary>
public sealed record NewCommentRequest(string? Content, string? ContentWarning = null, string? Visibility = null);

/// <summary>
/// Comments on posts here and on posts kept from other servers. A public or unlisted comment is readable by whoever
/// can open the post; a narrower one as <see cref="CommentAudience"/> says. Adding one needs sign-in. Authors remove their own comments; owners of posts here remove any.
/// </summary>
[AppScopes(Read = AppScopes.Read, Write = AppScopes.WriteComments)]
[ApiController]
public sealed class ApiCommentsController(
    IComments comments,
    IImageRepository images,
    IFollows follows,
    IAuthService authService,
    AppDbContext db,
    IOptions<FederationOptions>? options = null) : ControllerBase
{
    [HttpGet("/api/images/{id:guid}/comments")]
    public async Task<IActionResult> List(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        var post = await OpenPostAsync(id, viewer, cancellationToken);
        if (post is null)
        {
            return NotFound();
        }

        var list = await comments.ListAsync(Request, id, viewer?.Id, cancellationToken);
        return Ok(list.Select(c => ToResponse(c, viewer, post.OwnerId)).ToList());
    }

    /// <summary>Comments on a post the caller can open; on a public or unlisted one it goes to their followers too.</summary>
    [HttpPost("/api/images/{id:guid}/comments")]
    public async Task<IActionResult> Add(Guid id, [FromBody] NewCommentRequest body, CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized(new { error = "Authentication required." });
        }

        if (Validate(body) is { } error)
        {
            return ValidationProblem(error);
        }

        var post = await OpenPostAsync(id, viewer, cancellationToken);
        if (post is null)
        {
            return NotFound();
        }

        var comment = await comments.AddAsync(Request, viewer, post, body.Content!, body.ContentWarning, VisibilityOf(body), cancellationToken: cancellationToken);
        return StatusCode(StatusCodes.Status201Created, ToResponse(comment, viewer, post.OwnerId));
    }

    [HttpGet("/api/remote-posts/{id:guid}/comments")]
    public async Task<IActionResult> ListForRemote(Guid id, CancellationToken cancellationToken)
    {
        var (allowed, viewer) = await ApiRemotePostsController.ReaderAsync(authService, Request, options, cancellationToken);
        if (!allowed)
        {
            return Unauthorized();
        }

        if (!await ApiRemotePostsController.VisibleTo(db, viewer?.Id, followedOnly: false).AnyAsync(x => x.Id == id, cancellationToken))
        {
            return NotFound();
        }

        var list = await comments.ListForRemoteAsync(Request, id, viewer?.Id, cancellationToken);
        return Ok(list.Select(c => ToResponse(c, viewer, postOwnerId: null)).ToList());
    }

    /// <summary>Comments on a remote post the caller can read, and sends the comment to its author's server.</summary>
    [HttpPost("/api/remote-posts/{id:guid}/comments")]
    public async Task<IActionResult> AddToRemote(Guid id, [FromBody] NewCommentRequest body, CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        if (Validate(body) is { } error)
        {
            return ValidationProblem(error);
        }

        var post = await ApiRemotePostsController.VisibleTo(db, viewer.Id, followedOnly: false).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (post is null)
        {
            return NotFound();
        }

        var comment = await comments.AddToRemoteAsync(Request, viewer, post, body.Content!, body.ContentWarning, VisibilityOf(body), cancellationToken: cancellationToken);
        return StatusCode(StatusCodes.Status201Created, ToResponse(comment, viewer, postOwnerId: null));
    }

    /// <summary>Removes a comment: the caller's own, or any on the caller's post. Someone else's is reported missing.</summary>
    [HttpDelete("/api/comments/{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized(new { error = "Authentication required." });
        }

        var comment = await comments.FindAsync(id, cancellationToken);
        if (comment is null || !CanDelete(comment.LocalUserId, comment.Post?.OwnerId, viewer))
        {
            return NotFound();
        }

        await comments.DeleteAsync(Request, comment, cancellationToken);
        return NoContent();
    }

    private Task<AuthUser?> ViewerAsync(CancellationToken cancellationToken)
        => authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);

    private async Task<ImagePost?> OpenPostAsync(Guid id, AuthUser? viewer, CancellationToken cancellationToken)
    {
        var post = await images.FindAsync(id, cancellationToken);
        return post is not null && post.Visibility.CanOpen(await follows.AudienceAsync(post.OwnerId, viewer?.Id, cancellationToken)) ? post : null;
    }

    private static string? Validate(NewCommentRequest body)
    {
        var text = body.Content?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return "content is required.";
        }

        if (text.Length > PostLimits.MaxCommentLength)
        {
            return $"content must be at most {PostLimits.MaxCommentLength} characters.";
        }

        if (body.ContentWarning?.Trim().Length > PostLimits.MaxContentWarningLength)
        {
            return $"contentWarning must be at most {PostLimits.MaxContentWarningLength} characters.";
        }

        return string.IsNullOrWhiteSpace(body.Visibility) || PostVisibilityParser.TryParse(body.Visibility, out _)
            ? null
            : "visibility must be public, unlisted, followers or private.";
    }

    // Left out, the comment takes the post's visibility.
    private static PostVisibility? VisibilityOf(NewCommentRequest body)
        => !string.IsNullOrWhiteSpace(body.Visibility) && PostVisibilityParser.TryParse(body.Visibility, out var parsed) ? parsed : null;

    private static bool CanDelete(Guid? authorUserId, Guid? postOwnerId, AuthUser? viewer)
        => viewer is not null && (authorUserId == viewer.Id || postOwnerId == viewer.Id);

    private static object ToResponse(CommentView comment, AuthUser? viewer, Guid? postOwnerId) => new
    {
        comment.Id,
        kind = comment.Author.IsRemote ? "remote" : "local",
        comment.Author.Handle,
        comment.Author.Username,
        comment.Author.DisplayName,
        comment.Author.AvatarUrl,
        comment.Author.ProfileUrl,
        comment.Content,
        comment.ContentWarning,
        // The custom emoji in the text, warning and name.
        emojis = comment.Emojis ?? [],
        comment.Url,
        comment.CreatedUtc,
        // Public, Unlisted, FollowersOnly or Private, as posts give theirs.
        visibility = comment.Visibility.ToString(),
        // Handles in the text and who they are, since a bare @name in a remote comment is someone on its author's server.
        mentions = RemoteMentions.View(comment.Mentions ?? []),
        canDelete = CanDelete(comment.AuthorUserId, postOwnerId, viewer)
    };
}
