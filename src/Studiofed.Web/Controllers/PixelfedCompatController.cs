using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// The addresses a Pixelfed server used, for a server imported with import-pixelfed onto the same domain. Every
/// route answers 404 unless Federation:PixelfedCompatibility is on. The shared inbox's old address (/f/inbox) is
/// on <see cref="FederationController.SharedInbox"/>, so signatures are checked against the path they were made for.
/// </summary>
[ApiController]
public sealed class PixelfedCompatController(
    AppDbContext db,
    IActivityPubService activityPub,
    ILikes likes,
    IAnnounceActivityRepository shares,
    IComments comments,
    PublicUrls urls,
    IOptions<FederationOptions> options) : ControllerBase
{
    private bool Enabled => options.Value.PixelfedCompatibility;

    /// <summary>
    /// A Pixelfed post or comment id: the object for ActivityPub clients, its photo page for browsers. Pixelfed used
    /// one address for both.
    /// </summary>
    [HttpGet("/p/{username}/{id}")]
    public async Task<IActionResult> Status(string username, string id, CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return NotFound();
        }

        var uri = urls.Absolute(Request, $"/p/{username}/{id}");
        var post = await db.ImagePosts.AsNoTracking()
            .Include(x => x.Owner)
            .Include(x => x.Media)
            .FirstOrDefaultAsync(x => x.LegacyUri == uri, cancellationToken);
        if (post is not null)
        {
            if (!post.Visibility.IsLinkReadable())
            {
                return NotFound();
            }

            if (WantsHtml())
            {
                return Redirect($"/photo/{post.Id}");
            }

            await CustomEmojis.AttachAsync(db, [post], cancellationToken);
            var likeCount = await likes.CountAsync(post.Id, cancellationToken);
            var shareCount = await shares.CountByPostAsync(post.Id, cancellationToken);
            var replyCount = await comments.CountAsync(post.Id, cancellationToken);
            return ActivityJson(activityPub.BuildImageObject(Request, post, likeCount, shareCount, replyCount));
        }

        var commentId = await db.Comments.AsNoTracking()
            .Where(x => x.Uri == uri && x.LocalUserId != null)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var comment = commentId is { } found ? await comments.FindAsync(found, cancellationToken) : null;
        if (comment?.LocalUser is not { } author)
        {
            return NotFound();
        }

        var parent = comments.ParentOf(Request, comment);
        if (!parent.Visibility.IsLinkReadable() || !comment.IsOpen())
        {
            return NotFound();
        }

        if (WantsHtml())
        {
            return Redirect(comment.PostId is { } postId ? $"/photo/{postId}" : $"/remote/{comment.RemotePostId}");
        }

        return ActivityJson(activityPub.BuildCommentObject(Request, author.Username, comment, parent));
    }

    /// <summary>Pixelfed's web pages (/i/web/post/{id}, /i/web/profile/{id}), collections (/c/{id}) and stored images (/storage/…).</summary>
    [HttpGet("/i/web/{**rest}")]
    [HttpGet("/c/{id:long}")]
    [HttpGet("/storage/{**rest}")]
    public async Task<IActionResult> Moved(CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return NotFound();
        }

        var path = Request.Path.Value ?? string.Empty;
        var location = await db.LegacyRedirects.AsNoTracking()
            .Where(x => x.Path == path)
            .Select(x => x.Location)
            .FirstOrDefaultAsync(cancellationToken);
        if (location is not null)
        {
            return Redirect(location);
        }

        // Pixelfed's other pages (discover, notifications …) have nothing here to match; its home page is ours.
        return path.StartsWith("/i/web/", StringComparison.Ordinal) && WantsHtml() ? Redirect("/") : NotFound();
    }

    /// <summary>
    /// The inbox of Pixelfed's own server actor, which servers that knew this domain as Pixelfed still post to. Pixelfed
    /// did nothing with what came, and neither does this: it's accepted unread, so that they don't send it again.
    /// </summary>
    [HttpPost("/i/actor/inbox")]
    public IActionResult InstanceActorInbox() => Enabled ? Accepted() : NotFound();

    private static JsonResult ActivityJson(object value)
        => new(ActivityPubJson.Document(value)) { ContentType = "application/activity+json" };

    private bool WantsHtml()
    {
        var accept = Request.Headers.Accept.ToString();
        return accept.Contains("text/html", StringComparison.OrdinalIgnoreCase)
            && !accept.Contains("application/activity+json", StringComparison.OrdinalIgnoreCase)
            && !accept.Contains("application/ld+json", StringComparison.OrdinalIgnoreCase);
    }
}
