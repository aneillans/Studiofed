using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IAnnounceActivityRepository
{
    Task<AnnounceActivity> AddAsync(AnnounceActivity announce, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AnnounceActivity>> GetByPostAsync(Guid postId, int limit, CancellationToken cancellationToken = default);
    Task<int> CountByPostAsync(Guid postId, CancellationToken cancellationToken = default);
    Task<bool> RemoveAsync(Guid postId, string remoteActorId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The inboxes of the people elsewhere who boosted, liked or commented on a post, whose servers hold it whether or
    /// not anyone there follows its owner. Accounts blocked here, and those on suspended servers, are left out unless
    /// <paramref name="includeBlocked"/>: like Mastodon, they're told of deletions only. The default (for test doubles)
    /// knows of none.
    /// </summary>
    Task<IReadOnlyList<FollowerInbox>> ListInteractingInboxesAsync(Guid postId, bool includeBlocked = true, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<FollowerInbox>>([]);
}

public interface IDeleteActivityRepository
{
    Task<DeleteActivity> AddAsync(DeleteActivity delete, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DeleteActivity>> GetRecentAsync(int limit, CancellationToken cancellationToken = default);
}

public interface IUpdateActivityRepository
{
    Task<UpdateActivity> AddAsync(UpdateActivity update, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<UpdateActivity>> GetByPostAsync(Guid postId, CancellationToken cancellationToken = default);
}

public interface IUndoActivityRepository
{
    Task<UndoActivity> AddAsync(UndoActivity undo, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<UndoActivity>> GetRecentAsync(int limit, CancellationToken cancellationToken = default);
}

