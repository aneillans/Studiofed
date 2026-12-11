using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IBlockedDomainRepository
{
    Task<BlockedDomain> AddAsync(string domain, string reason, DomainBlockMode mode = DomainBlockMode.BlockAll, CancellationToken cancellationToken = default);
    Task<BlockedDomain?> FindAsync(string domain, CancellationToken cancellationToken = default);
    Task<bool> IsBlockedAsync(string domain, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BlockedDomain>> ListAsync(int limit, CancellationToken cancellationToken = default);
}

