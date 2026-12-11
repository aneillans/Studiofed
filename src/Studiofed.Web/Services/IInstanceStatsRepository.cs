namespace Studiofed.Web.Services;

public interface IInstanceStatsRepository
{
    Task<(int userCount, int postCount, int localCommentCount)> GetStatsAsync(CancellationToken cancellationToken = default);
}

