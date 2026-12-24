using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed class PostgresBlockedUserRepository(AppDbContext dbContext) : IBlockedUserRepository
{
    public async Task<BlockedUser> AddAsync(string remoteActorId, string reason, bool shadowSilence, CancellationToken cancellationToken = default)
    {
        var normalized = remoteActorId.Trim();
        var existing = await dbContext.BlockedUsers.FirstOrDefaultAsync(x => x.RemoteActorId == normalized, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var row = new BlockedUser
        {
            RemoteActorId = normalized,
            Reason = reason.Trim(),
            ShadowSilence = shadowSilence
        };

        dbContext.BlockedUsers.Add(row);
        await dbContext.SaveChangesAsync(cancellationToken);
        return row;
    }

    public Task<bool> IsBlockedAsync(string remoteActorId, CancellationToken cancellationToken = default)
        => dbContext.BlockedUsers.AnyAsync(x => x.RemoteActorId == remoteActorId.Trim(), cancellationToken);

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

