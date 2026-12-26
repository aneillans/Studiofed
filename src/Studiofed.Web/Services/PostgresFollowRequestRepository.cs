using System.Linq.Expressions;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Studiofed.Web.Services;

public sealed class PostgresFollowRequestRepository(AppDbContext dbContext) : IFollowRequestRepository
{
    public Task<FollowRequest?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => dbContext.FollowRequests.Include(x => x.LocalUser).Include(x => x.FollowerUser).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<FollowRequest> UpsertPendingAsync(FollowRequest request, Func<FollowRequest, bool, Task>? beforeSave = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        var existing = await HoldAsync(x => x.LocalUserId == request.LocalUserId && x.RemoteActorId == request.RemoteActorId, cancellationToken);

        if (existing is null)
        {
            request.ApprovedUtc = request.Approved ? DateTimeOffset.UtcNow : null;
            dbContext.FollowRequests.Add(request);
            await (beforeSave?.Invoke(request, request.Approved) ?? Task.CompletedTask);
            await SaveAsync(transaction, cancellationToken);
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

        await (beforeSave?.Invoke(existing, existing.Approved && !wasApproved) ?? Task.CompletedTask);
        await SaveAsync(transaction, cancellationToken);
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

    public async Task<FollowRequest?> DecideAsync(Guid id, Guid? localUserId, bool approve, string? reason, Func<FollowRequest, bool, Task> beforeSave, CancellationToken cancellationToken = default)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        var request = await HoldAsync(x => x.Id == id && (localUserId == null || x.LocalUserId == localUserId), cancellationToken);
        if (request?.LocalUser is null)
        {
            return null;
        }

        var changed = approve ? !request.Approved || request.Rejected : !request.Rejected;
        request.Approved = approve;
        request.ApprovedUtc = approve ? DateTimeOffset.UtcNow : null;
        request.Rejected = !approve;
        request.RejectedUtc = approve ? null : DateTimeOffset.UtcNow;
        request.RejectionReason = approve || string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        await beforeSave(request, changed);
        await SaveAsync(transaction, cancellationToken);
        return request;
    }

    public async Task<bool> RemoveByRemoteActorAsync(Guid localUserId, string remoteActorId, Func<FollowRequest, Task>? beforeSave = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        var row = await HoldAsync(x => x.LocalUserId == localUserId && x.RemoteActorId == remoteActorId, cancellationToken);
        if (row is null)
        {
            return false;
        }

        await (beforeSave?.Invoke(row) ?? Task.CompletedTask);
        dbContext.FollowRequests.Remove(row);
        await SaveAsync(transaction, cancellationToken);
        return true;
    }

    // The request as it's stored now, for the transaction alone: an answer and the same Follow arriving again would
    // otherwise each go by what it was before the other.
    private async Task<FollowRequest?> HoldAsync(Expression<Func<FollowRequest, bool>> which, CancellationToken cancellationToken)
    {
        if (dbContext.Database.IsNpgsql())
        {
            var id = await dbContext.FollowRequests.Where(which).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
            await dbContext.Database.ExecuteSqlAsync($"""SELECT 1 FROM "FollowRequests" WHERE "Id" = {id} FOR UPDATE""", cancellationToken);
        }

        var row = await dbContext.FollowRequests.Include(x => x.LocalUser).Include(x => x.FollowerUser).FirstOrDefaultAsync(which, cancellationToken);
        if (row is not null && dbContext.Database.IsNpgsql())
        {
            // The caller can have read it before.
            await dbContext.Entry(row).ReloadAsync(cancellationToken);
        }

        return row;
    }

    private async Task<IDbContextTransaction?> BeginAsync(CancellationToken cancellationToken)
        => dbContext.Database.IsNpgsql() && dbContext.Database.CurrentTransaction is null ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;

    private async Task SaveAsync(IDbContextTransaction? transaction, CancellationToken cancellationToken)
    {
        await dbContext.SaveChangesAsync(cancellationToken);
        await (transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask);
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
                // Blocking ends these; one that was being stored at the time goes shortly after.
                && !dbContext.BlockedUsers.Any(x => x.RemoteActorId == follow.RemoteActorId && !x.ShadowSilence)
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

