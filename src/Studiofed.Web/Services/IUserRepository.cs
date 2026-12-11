using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IUserRepository
{
    Task<LocalUser?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<LocalUser?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default);
    Task<LocalUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default);
    Task<LocalUser> CreateAsync(LocalUser user, CancellationToken cancellationToken = default);
    Task<LocalUser> UpdateAsync(LocalUser user, CancellationToken cancellationToken = default);
    /// <summary>Every account, suspended and deleted ones included (the admin list).</summary>
    Task<IReadOnlyList<LocalUser>> ListAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The account with this username even when it's suspended or deleted, which <see cref="FindByUsernameAsync"/>
    /// hides: for signing what such an account still sends, and for keeping its username taken.
    /// </summary>
    Task<LocalUser?> FindIncludingInactiveAsync(string username, CancellationToken cancellationToken = default)
        => FindByUsernameAsync(username, cancellationToken);
}

