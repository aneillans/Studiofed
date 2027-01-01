using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Remote posts in the same shape as local ones (see <see cref="ApiImagesController.ToResponse"/>), plus
/// <c>remote</c>, <c>url</c>, <c>sensitive</c> and <c>contentWarning</c>. Image URLs point at the author's server.
/// likeCount and boostCount only count likes and boosts from people here: other servers' aren't known. In the feed,
/// a post there because someone boosted it has <c>boostedBy</c> (the booster) and <c>boostedUtc</c>. A post from a
/// server blocked with reject media has <c>mediaHidden</c> and no image URLs: the SPA links to <c>url</c> instead.
/// In @studiofed/client it's RemotePost, in types.ts.
/// </summary>
internal static class RemotePostResponses
{
    public static object ToResponse(RemotePost post, LikeStats likes, BoostStats boosts = default, BoostedBy? boost = null)
    {
        var actor = post.RemoteActor!;
        var cover = post.Cover;
        var hidden = post.MediaHidden;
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
            // Handles in the caption and who they are, since a bare @name there is someone on the author's server.
            mentions = RemoteMentions.View(post.Mentions),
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
            mediaUrl = hidden ? null : cover?.Url,
            mediaCount = post.Media.Count,
            mediaHidden = hidden,
            likeCount = likes.Count,
            likedByMe = likes.LikedByMe,
            boostCount = boosts.Count,
            boostedByMe = boosts.BoostedByMe,
            post.Sensitive,
            post.ContentWarning,
            emojis = EmojiView.From(post.Emojis, actor.Emojis),
            license = post.License?.Info() is { } license ? new { license.Code, license.Name, license.Label, license.Url } : null,
            boostedBy = boost?.Account(),
            boostedUtc = boost?.BoostedUtc,
            media = post.Ordered.Select(m => new
            {
                m.Id,
                Url = hidden ? null : m.Url,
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

/// <summary>
/// Who boosted a post into a list, and when. <c>handle</c> is user@server for someone elsewhere and the bare username
/// for someone here, so <c>/@handle</c> opens their page either way.
/// </summary>
internal sealed record BoostedBy(string Handle, string DisplayName, string? AvatarUrl, string ProfileUrl, DateTimeOffset BoostedUtc, IReadOnlyList<EmojiView> Emojis)
{
    public static BoostedBy Remote(RemoteBoost boost)
    {
        var booster = boost.Booster!;
        return new(
            $"{booster.Username}@{booster.Domain}",
            string.IsNullOrWhiteSpace(booster.DisplayName) ? booster.Username : booster.DisplayName,
            booster.AvatarUrl,
            booster.ProfileUrl ?? booster.Uri,
            boost.BoostedUtc,
            EmojiView.From(booster.Emojis));
    }

    public static BoostedBy Local(LocalBoost boost) => new(
        boost.Booster.Username,
        string.IsNullOrWhiteSpace(boost.Booster.DisplayName) ? boost.Booster.Username : boost.Booster.DisplayName,
        MediaUrls.ResolveAvatarUrl(boost.Booster.Username, boost.Booster.IconUrl),
        $"/@{boost.Booster.Username}",
        boost.BoostedUtc,
        EmojiView.From(boost.Booster.Emojis));

    public object Account() => new { handle = Handle, displayName = DisplayName, avatarUrl = AvatarUrl, profileUrl = ProfileUrl, emojis = Emojis };

    /// <summary>The response for a boost by someone here, local or remote post alike.</summary>
    public static object ToResponse(LocalBoost boost, LikeStats likes, BoostStats boosts, string handleDomain)
        => boost.Post is { } post
            ? ApiImagesController.ToResponse(post, likes, handleDomain, boosts, Local(boost))
            : RemotePostResponses.ToResponse(boost.RemotePost!, likes, boosts, Local(boost));
}
