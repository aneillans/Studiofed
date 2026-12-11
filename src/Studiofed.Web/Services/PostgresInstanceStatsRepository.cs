using Studiofed.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed class PostgresInstanceStatsRepository(AppDbContext dbContext) : IInstanceStatsRepository
{
    public async Task<(int userCount, int postCount, int localCommentCount)> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        var users = await dbContext.LocalUsers.CountAsync(cancellationToken);
        var posts = await dbContext.ImagePosts.CountAsync(cancellationToken);
        return (users, posts, 0);
    }
}

