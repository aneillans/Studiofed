using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed class PostgresFollowRequestRepository(AppDbContext dbContext) : IFollowRequestRepository
{
    public Task<FollowRequest?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => dbContext.FollowRequests.Include(x => x.LocalUser).Include(x => x.FollowerUser).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<FollowRequest> UpsertPendingAsync(FollowRequest request, CancellationToken cancellationToken = default)
    {
        var existing = await dbContext.FollowRequests
            .FirstOrDefaultAsync(x => x.LocalUserId == request.LocalUserId && x.RemoteActorId == request.RemoteActorId, cancellationToken);

        if (existing is null)
        {
            request.ApprovedUtc = request.Approved ? DateTimeOffset.UtcNow : null;
            dbContext.FollowRequests.Add(request);
            await dbContext.SaveChangesAsync(cancellationToken);
            return request;
        }

        // Following again. A follower stays approved (servers re-send Follow after a Move, or when they've lost track
        // of the follow), as on Mastodon; otherwise it's a new request, approved now if the account approves follows
        // automatically.
        var wasApproved = existing.Approved && !existing.Rejected;
        existing.ActivityId = request.ActivityId;
        existing.RemoteInbox = request.RemoteInbox;
        existing.Rejected = false;
        existing.RejectionReason = null;
        existing.RejectedUtc = null;
        if (!wasApproved)
        {
            existing.Approved = request.Approved;
            existing.ApprovedUtc = request.Approved ? DateTimeOffset.UtcNow : null;
            existing.CreatedUtc = DateTimeOffset.UtcNow;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return existing;
    }

    public async Task<IReadOnlyList<FollowRequest>> ListPendingAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.FollowRequests
            .AsNoTracking()
            .Include(x => x.LocalUser).Include(x => x.FollowerUser)
            .Where(x => !x.Approved && !x.Rejected)
            .OrderBy(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FollowRequest>> ListPendingForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.FollowRequests
            .AsNoTracking()
            .Include(x => x.FollowerUser)
            .Where(x => x.LocalUserId == localUserId && !x.Approved && !x.Rejected)
            .OrderBy(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<FollowRequest?> ApproveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var request = await dbContext.FollowRequests.Include(x => x.LocalUser).Include(x => x.FollowerUser).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (request is null)
        {
            return null;
        }

        request.Approved = true;
        request.Rejected = false;
        request.RejectionReason = null;
        request.ApprovedUtc = DateTimeOffset.UtcNow;
        request.RejectedUtc = null;
        await dbContext.SaveChangesAsync(cancellationToken);
        return request;
    }

    public async Task<FollowRequest?> ApproveForUserAsync(Guid id, Guid localUserId, CancellationToken cancellationToken = default)
    {
        var request = await dbContext.FollowRequests
            .Include(x => x.LocalUser).Include(x => x.FollowerUser)
            .FirstOrDefaultAsync(x => x.Id == id && x.LocalUserId == localUserId, cancellationToken);
        if (request is null)
        {
            return null;
        }

        request.Approved = true;
        request.Rejected = false;
        request.RejectionReason = null;
        request.ApprovedUtc = DateTimeOffset.UtcNow;
        request.RejectedUtc = null;
        await dbContext.SaveChangesAsync(cancellationToken);
        return request;
    }

    public async Task<FollowRequest?> RejectAsync(Guid id, string? reason, CancellationToken cancellationToken = default)
    {
        var request = await dbContext.FollowRequests.Include(x => x.LocalUser).Include(x => x.FollowerUser).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (request is null)
        {
            return null;
        }

        request.Approved = false;
        request.ApprovedUtc = null;
        request.Rejected = true;
        request.RejectionReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        request.RejectedUtc = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return request;
    }

    public async Task<FollowRequest?> RejectForUserAsync(Guid id, Guid localUserId, string? reason, CancellationToken cancellationToken = default)
    {
        var request = await dbContext.FollowRequests
            .Include(x => x.LocalUser).Include(x => x.FollowerUser)
            .FirstOrDefaultAsync(x => x.Id == id && x.LocalUserId == localUserId, cancellationToken);
        if (request is null)
        {
            return null;
        }

        request.Approved = false;
        request.ApprovedUtc = null;
        request.Rejected = true;
        request.RejectionReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        request.RejectedUtc = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return request;
    }

    public async Task<bool> RemoveByRemoteActorAsync(Guid localUserId, string remoteActorId, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.FollowRequests
            .FirstOrDefaultAsync(x => x.LocalUserId == localUserId && x.RemoteActorId == remoteActorId, cancellationToken);
        if (row is null)
        {
            return false;
        }

        dbContext.FollowRequests.Remove(row);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(string username, int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.FollowRequests
            .AsNoTracking()
            .Include(x => x.LocalUser).Include(x => x.FollowerUser)
            .Where(x => x.Approved && x.LocalUser != null && x.LocalUser.Username == username)
            .OrderByDescending(x => x.ApprovedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.FollowRequests
            .AsNoTracking()
            .Include(x => x.FollowerUser)
            .Where(x => x.Approved && x.LocalUserId == localUserId)
            .OrderByDescending(x => x.ApprovedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FollowerInbox>> ListFollowerInboxesAsync(IReadOnlyCollection<Guid> localUserIds, CancellationToken cancellationToken = default)
    {
        var inboxes = await (
            from follow in dbContext.FollowRequests.AsNoTracking()
            where localUserIds.Contains(follow.LocalUserId) && follow.Approved && !follow.Rejected
                && follow.FollowerUserId == null && follow.RemoteInbox != ""
            join actor in dbContext.RemoteActors on follow.RemoteActorId equals actor.Uri into actors
            from actor in actors.DefaultIfEmpty()
            select new { follow.RemoteInbox, SharedInbox = actor == null ? null : actor.SharedInbox })
            .Distinct()
            .ToListAsync(cancellationToken);
        return [.. inboxes.Where(x => !string.IsNullOrWhiteSpace(x.RemoteInbox)).Select(x => FollowerInbox.For(x.RemoteInbox, x.SharedInbox))];
    }

    public async Task<IReadOnlyList<FollowRequest>> ListApprovedPageAsync(Guid localUserId, int skip, int take, CancellationToken cancellationToken = default)
    {
        return await dbContext.FollowRequests
            .AsNoTracking()
            .Where(x => x.Approved && x.LocalUserId == localUserId)
            .OrderByDescending(x => x.ApprovedUtc).ThenBy(x => x.Id)
            .Skip(skip)
            .Take(take)
            .ToListAsync(cancellationToken);
    }

    public Task<int> CountApprovedForUserAsync(Guid localUserId, CancellationToken cancellationToken = default)
        => dbContext.FollowRequests.CountAsync(x => x.Approved && x.LocalUserId == localUserId, cancellationToken);
}

