using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IActivityPubService
{
    object BuildWebFinger(HttpRequest request, string username);
    object BuildActor(HttpRequest request, LocalUser user);
    object BuildFollowersCollection(HttpRequest request, string username, IReadOnlyList<string> actorIds);
    object BuildFollowingCollection(HttpRequest request, string username, IReadOnlyList<string> actorIds);
    object BuildFollowActivity(HttpRequest request, LocalUser user, string targetActorUri, string followActivityId);
    object BuildCreateActivity(HttpRequest request, ImagePost post);

    /// <summary>An Update carrying the post as it is now, addressed by its current visibility.</summary>
    object BuildUpdateActivity(HttpRequest request, ImagePost post);

    /// <summary>A Delete of the post, addressed as it was under <paramref name="addressedAs"/>, the audience that holds it.</summary>
    object BuildDeleteActivity(HttpRequest request, ImagePost post, PostVisibility addressedAs);
    object BuildUpdateActorActivity(HttpRequest request, LocalUser user);
    object BuildAcceptFollowActivity(HttpRequest request, LocalUser user, string followerActorId, string followActivityId);
    object BuildRejectFollowActivity(HttpRequest request, LocalUser user, string followerActorId, string followActivityId);

    /// <summary>A Like of <paramref name="objectUri"/> (a remote post) by the local user <paramref name="actorUsername"/>.</summary>
    object BuildLikeActivity(HttpRequest request, string actorUsername, string objectUri, string likeActivityId);
    object BuildUndoActivity(HttpRequest request, string actorUsername, object targetObject);

    /// <summary>
    /// An Announce (boost) of <paramref name="objectUri"/> by the local user <paramref name="actorUsername"/>, addressed
    /// as Mastodon addresses a reblog: public, or to followers with the public in cc when the boosted post is unlisted.
    /// The author is in cc either way, so their server counts the boost.
    /// </summary>
    object BuildAnnounceActivity(HttpRequest request, string actorUsername, string announceActivityId, string objectUri, string authorUri, bool unlisted, DateTimeOffset published);

    /// <summary>A local comment as a Note replying to <paramref name="parent"/>, without a context (for embedding).</summary>
    object BuildCommentObject(HttpRequest request, string authorUsername, Comment comment, CommentParent parent);

    object BuildCreateCommentActivity(HttpRequest request, string authorUsername, Comment comment, CommentParent parent);

    /// <summary>A Delete of a local comment, addressed as its Create was.</summary>
    object BuildDeleteCommentActivity(HttpRequest request, string authorUsername, Comment comment, CommentParent parent);
    object BuildImageObject(HttpRequest request, ImagePost post, int likesCount, int sharesCount, int repliesCount);
}

