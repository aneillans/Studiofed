using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed class PostgresAnnounceActivityRepository(AppDbContext dbContext) : IAnnounceActivityRepository
{
    public async Task<AnnounceActivity> AddAsync(AnnounceActivity announce, CancellationToken cancellationToken = default)
    {
        dbContext.AnnounceActivities.Add(announce);
        await dbContext.SaveChangesAsync(cancellationToken);
        return announce;
    }

    public async Task<IReadOnlyList<AnnounceActivity>> GetByPostAsync(Guid postId, int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.AnnounceActivities
            .AsNoTracking()
            .Include(x => x.LocalUser)
            .Where(x => x.PostId == postId)
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public Task<int> CountByPostAsync(Guid postId, CancellationToken cancellationToken = default)
        => dbContext.AnnounceActivities.CountAsync(x => x.PostId == postId, cancellationToken);

    public async Task<bool> RemoveAsync(Guid postId, string remoteActorId, CancellationToken cancellationToken = default)
    {
        var announce = await dbContext.AnnounceActivities
            .FirstOrDefaultAsync(x => x.PostId == postId && x.RemoteActorId == remoteActorId, cancellationToken);

        if (announce is null) return false;

        dbContext.AnnounceActivities.Remove(announce);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<FollowerInbox>> ListInteractingInboxesAsync(Guid postId, bool includeBlocked = true, CancellationToken cancellationToken = default)
    {
        var actors = dbContext.AnnounceActivities.Where(x => x.PostId == postId && x.RemoteActorId != null).Select(x => x.RemoteActorId!)
            .Union(dbContext.LikeActivities.Where(x => x.PostId == postId && x.RemoteActorId != null).Select(x => x.RemoteActorId!))
            .Union(dbContext.Comments.Where(x => x.PostId == postId && x.RemoteActorId != null).Select(x => x.RemoteActorId!));
        var inboxes = await dbContext.RemoteActors.AsNoTracking()
            .Where(x => actors.Contains(x.Uri) && x.Inbox != "")
            .Select(x => new { x.Uri, x.Inbox, x.SharedInbox })
            .ToListAsync(cancellationToken);
        if (!includeBlocked)
        {
            var (blocked, _) = await InboundChecks.RestrictedAsync(dbContext, [.. inboxes.Select(x => x.Uri)], cancellationToken);
            inboxes.RemoveAll(x => blocked.Contains(x.Uri));
        }

        return [.. inboxes.Select(x => FollowerInbox.For(x.Inbox, x.SharedInbox)).Distinct()];
    }
}

public sealed class PostgresDeleteActivityRepository(AppDbContext dbContext) : IDeleteActivityRepository
{
    public async Task<DeleteActivity> AddAsync(DeleteActivity delete, CancellationToken cancellationToken = default)
    {
        dbContext.DeleteActivities.Add(delete);
        await dbContext.SaveChangesAsync(cancellationToken);
        return delete;
    }

    public async Task<IReadOnlyList<DeleteActivity>> GetRecentAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.DeleteActivities
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }
}

public sealed class PostgresUpdateActivityRepository(AppDbContext dbContext) : IUpdateActivityRepository
{
    public async Task<UpdateActivity> AddAsync(UpdateActivity update, CancellationToken cancellationToken = default)
    {
        dbContext.UpdateActivities.Add(update);
        await dbContext.SaveChangesAsync(cancellationToken);
        return update;
    }

    public async Task<IReadOnlyList<UpdateActivity>> GetByPostAsync(Guid postId, CancellationToken cancellationToken = default)
    {
        return await dbContext.UpdateActivities
            .AsNoTracking()
            .Where(x => x.PostId == postId)
            .OrderByDescending(x => x.CreatedUtc)
            .ToListAsync(cancellationToken);
    }
}

public sealed class PostgresUndoActivityRepository(AppDbContext dbContext) : IUndoActivityRepository
{
    public async Task<UndoActivity> AddAsync(UndoActivity undo, CancellationToken cancellationToken = default)
    {
        dbContext.UndoActivities.Add(undo);
        await dbContext.SaveChangesAsync(cancellationToken);
        return undo;
    }

    public async Task<IReadOnlyList<UndoActivity>> GetRecentAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.UndoActivities
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }
}

