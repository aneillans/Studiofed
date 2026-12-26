using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IBlockedUserRepository
{
    /// <summary>
    /// Blocks an account, or limits it. One already on the list gets the new reason and kind. Blocking also ends its follows
    /// of people here (see <see cref="FollowAnswers.EndAllAsync"/>), which lifting the block doesn't bring back.
    /// </summary>
    Task<BlockedUser> AddAsync(HttpRequest request, string remoteActorId, string reason, bool shadowSilence, CancellationToken cancellationToken = default);
    Task<BlockedUser?> FindAsync(string remoteActorId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BlockedUser>> ListAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends the follows blocked accounts still have: from before blocking did that, or that were being stored at the time.
    /// Returns how many accounts had any. Does nothing without Federation:PublicBaseUrl, as nothing then says which address
    /// was followed. The default is for test doubles.
    /// </summary>
    Task<int> EndLeftFollowsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
}

public interface IModerationRepository
{
    Task<ModerationReport> AddReportAsync(ModerationReport report, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ModerationReport>> ListReportsAsync(string? status, int limit, CancellationToken cancellationToken = default);

    /// <summary>What the reports name that's still here: posts, and comments with the post each is on.</summary>
    Task<(IReadOnlySet<Guid> Posts, IReadOnlyDictionary<Guid, Comment> Comments)> FindReportedAsync(IReadOnlyCollection<ModerationReport> reports, CancellationToken cancellationToken = default);
    Task<ModerationReport?> ResolveReportAsync(Guid id, CancellationToken cancellationToken = default);
}

