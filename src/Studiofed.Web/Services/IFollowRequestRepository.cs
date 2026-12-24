using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// A remote follower's inbox, and where what's sent to followers goes: their server's shared inbox when it has one, so
/// everyone there is reached with one delivery.
/// </summary>
public readonly record struct FollowerInbox(string Inbox, string Destination)
{
    /// <summary>A shared inbox is only used on the same server as the follower's own.</summary>
    public static FollowerInbox For(string inbox, string? sharedInbox)
        => new(inbox, Uri.TryCreate(inbox, UriKind.Absolute, out var own)
            && Uri.TryCreate(sharedInbox, UriKind.Absolute, out var shared)
            && own.Scheme == shared.Scheme
            && string.Equals(own.Authority, shared.Authority, StringComparison.OrdinalIgnoreCase)
                ? sharedInbox!
                : inbox);
}

public interface IFollowRequestRepository
{
    /// <summary>
    /// The inboxes of every approved remote follower of any of these accounts. The default (for test doubles) knows of
    /// no shared inboxes.
    /// </summary>
    async Task<IReadOnlyList<FollowerInbox>> ListFollowerInboxesAsync(IReadOnlyCollection<Guid> localUserIds, CancellationToken cancellationToken = default)
    {
        var found = new List<FollowerInbox>();
        foreach (var id in localUserIds)
        {
            found.AddRange((await ListApprovedForUserAsync(id, int.MaxValue, cancellationToken))
                .Where(x => x.FollowerUserId is null && !string.IsNullOrWhiteSpace(x.RemoteInbox))
                .Select(x => new FollowerInbox(x.RemoteInbox, x.RemoteInbox)));
        }

        return [.. found.Distinct()];
    }

    /// <summary>
    /// Stores a Follow that arrived. <paramref name="beforeSave"/> gets the row as it will be stored and whether this made
    /// them a follower; what it queues is saved with it.
    /// </summary>
    Task<FollowRequest> UpsertPendingAsync(FollowRequest request, Func<FollowRequest, bool, Task>? beforeSave = null, CancellationToken cancellationToken = default);
    Task<FollowRequest?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FollowRequest>> ListPendingAsync(int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FollowRequest>> ListPendingForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Approves or rejects a request, of <paramref name="localUserId"/>'s only unless that's null. Null if there's no
    /// such request. <paramref name="beforeSave"/> gets the row and whether this changed the decision; what it queues is
    /// saved with it. Callers use <see cref="FollowAnswers.DecideAsync"/>, which tells the follower's server.
    /// </summary>
    Task<FollowRequest?> DecideAsync(Guid id, Guid? localUserId, bool approve, string? reason, Func<FollowRequest, bool, Task> beforeSave, CancellationToken cancellationToken = default);

    /// <summary>Removes a follower or their request. What <paramref name="beforeSave"/> queues is saved with it. False if there was none.</summary>
    Task<bool> RemoveByRemoteActorAsync(Guid localUserId, string remoteActorId, Func<FollowRequest, Task>? beforeSave = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(string username, int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default);

    /// <summary>One page of an account's approved followers, newest first, paged in the database.</summary>
    Task<IReadOnlyList<FollowRequest>> ListApprovedPageAsync(Guid localUserId, int skip, int take, CancellationToken cancellationToken = default);

    Task<int> CountApprovedForUserAsync(Guid localUserId, CancellationToken cancellationToken = default);
}

