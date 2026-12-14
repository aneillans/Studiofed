using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IBlockedDomainRepository
{
    /// <summary>The block that applies to a host or URL (the most specific one covering it), or null.</summary>
    Task<BlockedDomain?> RuleForAsync(string hostOrUri, CancellationToken cancellationToken = default);

    /// <summary>Whether the server a host or URL names is suspended.</summary>
    Task<bool> IsBlockedAsync(string hostOrUri, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BlockedDomain>> ListAsync(int limit, CancellationToken cancellationToken = default);
}
