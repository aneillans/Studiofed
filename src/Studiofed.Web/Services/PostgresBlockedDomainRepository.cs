using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed class PostgresBlockedDomainRepository(AppDbContext dbContext) : IBlockedDomainRepository
{
    public async Task<BlockedDomain> AddAsync(string domain, string reason, DomainBlockMode mode = DomainBlockMode.BlockAll, CancellationToken cancellationToken = default)
    {
        var normalized = domain.Trim().ToLowerInvariant();
        var existing = await dbContext.BlockedDomains.FirstOrDefaultAsync(x => x.Domain == normalized, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var row = new BlockedDomain
        {
            Domain = normalized,
            Reason = reason.Trim(),
            Mode = mode
        };

        dbContext.BlockedDomains.Add(row);
        await dbContext.SaveChangesAsync(cancellationToken);
        return row;
    }

    public Task<bool> IsBlockedAsync(string domain, CancellationToken cancellationToken = default)
        => dbContext.BlockedDomains.AnyAsync(x => x.Domain == domain.Trim().ToLowerInvariant(), cancellationToken);

    public Task<BlockedDomain?> FindAsync(string domain, CancellationToken cancellationToken = default)
        => dbContext.BlockedDomains
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Domain == domain.Trim().ToLowerInvariant(), cancellationToken);

    public async Task<IReadOnlyList<BlockedDomain>> ListAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.BlockedDomains
            .AsNoTracking()
            .OrderBy(x => x.Domain)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }
}

