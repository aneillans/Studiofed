using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// Who can read a comment, which has its own visibility as a Mastodon reply does. Anyone who can open its post reads a
/// public or unlisted comment. Otherwise its author does, the post's author does (a reply is always addressed to
/// them), and so do the local people it's addressed to (<see cref="Comment.AddressedUserIds"/>); a followers-only
/// comment also reaches the commenter's followers. Opening the post is checked separately, so this only narrows it.
/// </summary>
public static class CommentAudience
{
    /// <summary>Whether anyone who can open the post reads it, so it can be counted, listed and fetched openly.</summary>
    public static bool IsOpen(this Comment comment) => comment.Visibility.IsLinkReadable();

    /// <summary>The comments <paramref name="viewerId"/> can read (null for someone signed out).</summary>
    public static IQueryable<Comment> ReadableBy(this IQueryable<Comment> comments, AppDbContext db, Guid? viewerId)
        => viewerId is not { } viewer
            ? comments.Where(c => c.Visibility == PostVisibility.Public || c.Visibility == PostVisibility.Unlisted)
            : comments.Where(c =>
                c.Visibility == PostVisibility.Public
                || c.Visibility == PostVisibility.Unlisted
                || c.LocalUserId == viewer
                || (c.Post != null && c.Post.OwnerId == viewer)
                || c.AddressedUserIds.Contains(viewer)
                || (c.Visibility == PostVisibility.FollowersOnly
                    && ((c.LocalUserId != null && db.FollowRequests.Any(f =>
                            f.LocalUserId == c.LocalUserId && f.FollowerUserId == viewer && f.Approved && !f.Rejected))
                        || (c.RemoteActorId != null && db.RemoteFollows.Any(f =>
                            f.LocalUserId == viewer && f.State == RemoteFollowState.Accepted && f.RemoteActor!.Uri == c.RemoteActorId)))));

    /// <summary>
    /// The visibility a new comment gets: what was asked for, but never wider than the post it replies to, so a reply
    /// can't carry a followers-only post further than the post went. Nothing asked for means as visible as the post,
    /// as Mastodon apps default a reply to its post's visibility.
    /// </summary>
    public static PostVisibility For(PostVisibility? requested, PostVisibility post)
        => requested is { } asked && asked > post ? asked : post;
}
