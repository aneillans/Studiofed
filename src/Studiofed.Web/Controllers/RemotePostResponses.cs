using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Remote posts in the same shape as local ones (see <see cref="ApiImagesController.ToResponse"/>), plus
/// <c>remote</c>, <c>url</c>, <c>sensitive</c> and <c>contentWarning</c>. Image URLs point at the author's server.
/// likeCount only counts likes from people here: other servers' likes aren't known. In the feed, a post there because
/// someone boosted it has <c>boostedBy</c> (the booster) and <c>boostedUtc</c>.
/// </summary>
internal static class RemotePostResponses
{
    public static object ToResponse(RemotePost post, LikeStats likes, RemoteBoost? boost = null)
    {
        var booster = boost?.Booster;
        var actor = post.RemoteActor!;
        var cover = post.Cover;
        return new
        {
            post.Id,
            remote = true,
            username = $"{actor.Username}@{actor.Domain}",
            displayName = string.IsNullOrWhiteSpace(actor.DisplayName) ? actor.Username : actor.DisplayName,
            avatarUrl = actor.AvatarUrl,
            domain = actor.Domain,
            url = post.Url ?? post.Uri,
            caption = post.Content,
            altText = cover?.AltText,
            visibility = post.Visibility.ToString(),
            post.Tags,
            createdUtc = post.PublishedUtc,
            updatedUtc = post.UpdatedUtc,
            width = cover?.Width,
            height = cover?.Height,
            blurHash = cover?.BlurHash,
            // A GIF sent as an MP4 plays in a <video>; the SPA reads mediaKind to know.
            animated = cover?.Kind == RemoteMediaKind.Gif,
            mediaKind = cover?.Kind.ToString().ToLowerInvariant(),
            exif = (object?)null,
            mediaUrl = cover?.Url,
            mediaCount = post.Media.Count,
            likeCount = likes.Count,
            likedByMe = likes.LikedByMe,
            post.Sensitive,
            post.ContentWarning,
            license = post.License?.Info() is { } license ? new { license.Code, license.Name, license.Label, license.Url } : null,
            boostedBy = booster is null ? null : new
            {
                handle = $"{booster.Username}@{booster.Domain}",
                displayName = string.IsNullOrWhiteSpace(booster.DisplayName) ? booster.Username : booster.DisplayName,
                avatarUrl = booster.AvatarUrl,
                profileUrl = booster.ProfileUrl ?? booster.Uri
            },
            boostedUtc = boost?.BoostedUtc,
            media = post.Ordered.Select(m => new
            {
                m.Id,
                m.Url,
                m.Width,
                m.Height,
                m.BlurHash,
                m.AltText,
                kind = m.Kind.ToString().ToLowerInvariant(),
                animated = m.Kind == RemoteMediaKind.Gif,
                exif = (object?)null
            }).ToList()
        };
    }
}
