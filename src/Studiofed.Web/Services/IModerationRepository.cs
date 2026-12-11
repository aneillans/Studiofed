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
    Task<ModerationReport?> ResolveReportAsync(Guid id, CancellationToken cancellationToken = default);
}

