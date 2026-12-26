using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IImageRepository
{
    /// <summary>
    /// Saves a new post. <paramref name="queue"/>, here and below, runs just before the save, once the post has its
    /// custom emoji: the activities it queues are stored with the change or not at all.
    /// </summary>
    Task<ImagePost> AddAsync(ImagePost post, Func<Task>? queue = null, CancellationToken cancellationToken = default);

    // Newest first. before pages back: only posts created earlier than it.
    Task<IReadOnlyList<ImagePost>> ListPublicAsync(int limit, string? tag = null, DateTimeOffset? before = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ImagePost>> ListForUserAsync(string username, int limit, PostAudience audience = PostAudience.Anyone, DateTimeOffset? before = null, CancellationToken cancellationToken = default);
    Task<ImagePost?> FindAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the owner-editable fields: caption, each image's alt text, tags, mentions, visibility, licence, sensitivity
    /// and the edit time. <paramref name="edit"/> is given the post as it's stored now, and nobody else can change it until
    /// it's saved, so of two edits at once neither undoes the other. <paramref name="first"/> runs in the same transaction,
    /// before the post is held. Gives the post as saved, or null if there's no such post.
    /// </summary>
    Task<ImagePost?> UpdateAsync(Guid id, Func<ImagePost, Task> edit, Func<ImagePost, Task>? queue = null, Func<Task>? first = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the post and the likes and shares recorded against it, which are still there when <paramref name="queue"/> is
    /// given the post as it's stored now. False if it didn't exist.
    /// </summary>
    Task<bool> DeleteAsync(Guid id, Func<ImagePost, Task>? queue = null, CancellationToken cancellationToken = default);

    /// <summary>Images whose EXIF hasn't been checked yet, oldest post first.</summary>
    Task<IReadOnlyList<PostMedia>> ListMissingExifAsync(int limit, CancellationToken cancellationToken = default);

    Task SetExifAsync(Guid mediaId, PhotoExif exif, CancellationToken cancellationToken = default);

    /// <summary>
    /// The posts either side of <paramref name="post"/> in its owner's stream, which runs newest first:
    /// previous is the next-newer post and next the next-older one, among the posts
    /// <paramref name="audience"/> sees listed.
    /// </summary>
    Task<(Guid? PreviousId, Guid? NextId)> FindAdjacentForOwnerAsync(ImagePost post, PostAudience audience, CancellationToken cancellationToken = default);

    /// <summary>The most used tags on public posts created since <paramref name="since"/>, most used first.</summary>
    Task<IReadOnlyList<TagCount>> ListTrendingTagsAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken = default);
}

