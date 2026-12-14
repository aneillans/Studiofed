using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed class PostgresBlockedDomainRepository(AppDbContext dbContext) : IBlockedDomainRepository
{
    public Task<BlockedDomain?> RuleForAsync(string hostOrUri, CancellationToken cancellationToken = default)
        => DomainBlocks.RuleForAsync(dbContext, hostOrUri, cancellationToken);

    public Task<bool> IsBlockedAsync(string hostOrUri, CancellationToken cancellationToken = default)
        => DomainBlocks.IsSuspendedAsync(dbContext, hostOrUri, cancellationToken);

    public async Task<IReadOnlyList<BlockedDomain>> ListAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.BlockedDomains
            .AsNoTracking()
            .OrderBy(x => x.Domain)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }
}
