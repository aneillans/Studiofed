using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Studiofed.Web.Services;

public sealed class PostgresBlockedUserRepository(AppDbContext dbContext, IActivityPubService activityPub, PublicUrls urls, ILogger<PostgresBlockedUserRepository> logger) : IBlockedUserRepository
{
    public async Task<BlockedUser> AddAsync(HttpRequest request, string remoteActorId, string reason, bool shadowSilence, CancellationToken cancellationToken = default)
    {
        try
        {
            return await SaveAsync(request, remoteActorId.Trim(), reason.Trim(), shadowSilence, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsDuplicate())
        {
            // Someone else added it at the same moment.
            dbContext.ChangeTracker.Clear();
            return await SaveAsync(request, remoteActorId.Trim(), reason.Trim(), shadowSilence, cancellationToken);
        }
    }

    private async Task<BlockedUser> SaveAsync(HttpRequest request, string actor, string reason, bool shadowSilence, CancellationToken cancellationToken)
    {
        await using var transaction = await BeginAsync(cancellationToken);

        // Locked, so a block being lifted at the same moment is either gone by now, and made again, or lifted after this.
        var row = transaction is null
            ? await dbContext.BlockedUsers.FirstOrDefaultAsync(x => x.RemoteActorId == actor, cancellationToken)
            : (await dbContext.BlockedUsers.FromSql($"""SELECT * FROM "BlockedUsers" WHERE "RemoteActorId" = {actor} FOR UPDATE""").ToListAsync(cancellationToken)).FirstOrDefault();
        if (row is null)
        {
            row = new BlockedUser { RemoteActorId = actor };
            dbContext.BlockedUsers.Add(row);
        }

        row.Reason = reason;
        row.ShadowSilence = shadowSilence;
        if (!shadowSilence)
        {
            await FollowAnswers.EndAllAsync(dbContext, activityPub, request, [actor], cancellationToken);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await (transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask);
        return row;
    }

    public async Task<int> EndLeftFollowsAsync(CancellationToken cancellationToken = default)
    {
        if (urls.BaseUrl is null)
        {
            return 0;
        }

        var request = Accounts.RequestFor(urls.BaseUrl);
        var actors = await dbContext.FollowRequests.IgnoreQueryFilters()
            .Where(x => x.FollowerUserId == null && dbContext.BlockedUsers.Any(b => b.RemoteActorId == x.RemoteActorId && !b.ShadowSilence))
            .Select(x => x.RemoteActorId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var done = 0;
        foreach (var actor in actors)
        {
            try
            {
                await using var transaction = await BeginAsync(cancellationToken);
                var ended = await FollowAnswers.EndAllAsync(dbContext, activityPub, request, [actor], cancellationToken);

                // Asked after the follows are read: if the block has been lifted since the list was made, they can be new.
                if (await dbContext.BlockedUsers.AnyAsync(x => x.RemoteActorId == actor && !x.ShadowSilence, cancellationToken))
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                    await (transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask);
                    logger.LogInformation("Ended {Follows} follows that blocked account {Actor} still had", ended, actor);
                    done++;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Ending the follows of blocked account {Actor} failed; it's tried again on the next run", actor);
            }

            // What one left unsaved isn't the next one's to save.
            dbContext.ChangeTracker.Clear();
        }

        return done;
    }

    private async Task<IDbContextTransaction?> BeginAsync(CancellationToken cancellationToken)
        => dbContext.Database.IsNpgsql() ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;

    public Task<BlockedUser?> FindAsync(string remoteActorId, CancellationToken cancellationToken = default)
        => dbContext.BlockedUsers.AsNoTracking().FirstOrDefaultAsync(x => x.RemoteActorId == remoteActorId.Trim(), cancellationToken);

    public async Task<IReadOnlyList<BlockedUser>> ListAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.BlockedUsers
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }
}

public sealed class PostgresModerationRepository(AppDbContext dbContext) : IModerationRepository
{
    public async Task<ModerationReport> AddReportAsync(ModerationReport report, CancellationToken cancellationToken = default)
    {
        dbContext.ModerationReports.Add(report);
        await dbContext.SaveChangesAsync(cancellationToken);
        return report;
    }

    public async Task<IReadOnlyList<ModerationReport>> ListReportsAsync(string? status, int limit, CancellationToken cancellationToken = default)
    {
        IQueryable<ModerationReport> query = dbContext.ModerationReports.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(x => x.Status == status);
        }

        return await query
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<(IReadOnlySet<Guid> Posts, IReadOnlyDictionary<Guid, Comment> Comments)> FindReportedAsync(IReadOnlyCollection<ModerationReport> reports, CancellationToken cancellationToken = default)
    {
        var postIds = reports.SelectMany(PostsOf).Distinct().ToList();
        var commentIds = reports.SelectMany(x => x.TargetCommentIds).Distinct().ToList();
        var posts = await dbContext.ImagePosts.Where(x => postIds.Contains(x.Id)).Select(x => x.Id).ToListAsync(cancellationToken);
        var comments = await dbContext.Comments.AsNoTracking().Include(x => x.Post).Include(x => x.RemotePost).Where(x => commentIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        return (posts.ToHashSet(), comments);
    }

    /// <summary>Every post a report names, whether staff here made it or another server.</summary>
    public static IEnumerable<Guid> PostsOf(ModerationReport report)
        => report.TargetPostId is { } id ? report.TargetPostIds.Prepend(id).Distinct() : report.TargetPostIds;

    /// <summary>
    /// A reported comment's text, for staff: only what anyone with the link could read. A comment stays as it was when
    /// its post is restricted, so both count.
    /// </summary>
    public static string? OpenText(Comment comment)
        => comment.IsOpen() && (comment.Post?.Visibility.IsLinkReadable() ?? comment.RemotePost?.Visibility is RemotePostVisibility.Public or RemotePostVisibility.Unlisted)
            ? comment.Content
            : null;

    public async Task<ModerationReport?> ResolveReportAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.ModerationReports.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null)
        {
            return null;
        }

        row.Status = "resolved";
        row.ResolvedUtc = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return row;
    }
}

