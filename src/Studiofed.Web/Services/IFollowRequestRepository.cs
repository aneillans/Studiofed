using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IFollowRequestRepository
{
    Task<FollowRequest> UpsertPendingAsync(FollowRequest request, CancellationToken cancellationToken = default);
    Task<FollowRequest?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FollowRequest>> ListPendingAsync(int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FollowRequest>> ListPendingForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default);
    Task<FollowRequest?> ApproveAsync(Guid id, CancellationToken cancellationToken = default);
    Task<FollowRequest?> ApproveForUserAsync(Guid id, Guid localUserId, CancellationToken cancellationToken = default);
    Task<FollowRequest?> RejectAsync(Guid id, string? reason, CancellationToken cancellationToken = default);
    Task<FollowRequest?> RejectForUserAsync(Guid id, Guid localUserId, string? reason, CancellationToken cancellationToken = default);
    Task<bool> RemoveByRemoteActorAsync(Guid localUserId, string remoteActorId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(string username, int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default);

    /// <summary>One page of an account's approved followers, newest first, paged in the database.</summary>
    Task<IReadOnlyList<FollowRequest>> ListApprovedPageAsync(Guid localUserId, int skip, int take, CancellationToken cancellationToken = default);

    Task<int> CountApprovedForUserAsync(Guid localUserId, CancellationToken cancellationToken = default);
}

