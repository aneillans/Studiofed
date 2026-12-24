using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IBlockedUserRepository
{
    Task<BlockedUser> AddAsync(string remoteActorId, string reason, bool shadowSilence, CancellationToken cancellationToken = default);
    Task<bool> IsBlockedAsync(string remoteActorId, CancellationToken cancellationToken = default);
    Task<BlockedUser?> FindAsync(string remoteActorId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BlockedUser>> ListAsync(int limit, CancellationToken cancellationToken = default);
}

public interface IModerationRepository
{
    Task<ModerationReport> AddReportAsync(ModerationReport report, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ModerationReport>> ListReportsAsync(string? status, int limit, CancellationToken cancellationToken = default);

    /// <summary>What the reports name that's still here: posts, and comments with the post each is on.</summary>
    Task<(IReadOnlySet<Guid> Posts, IReadOnlyDictionary<Guid, Comment> Comments)> FindReportedAsync(IReadOnlyCollection<ModerationReport> reports, CancellationToken cancellationToken = default);
    Task<ModerationReport?> ResolveReportAsync(Guid id, CancellationToken cancellationToken = default);
}

