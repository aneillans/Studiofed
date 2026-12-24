using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed class PostgresUserRepository(AppDbContext dbContext) : IUserRepository
{
    public Task<LocalUser?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => WithEmojisAsync(dbContext.LocalUsers.FirstOrDefaultAsync(x => x.Id == id, cancellationToken), cancellationToken);

    // Usernames are matched regardless of case, as on Mastodon: @Alice and @alice are the same person.
    public Task<LocalUser?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        var lowered = username.ToLower();
        return WithEmojisAsync(dbContext.LocalUsers.FirstOrDefaultAsync(x => x.Username.ToLower() == lowered, cancellationToken), cancellationToken);
    }

    public Task<LocalUser?> FindIncludingInactiveAsync(string username, CancellationToken cancellationToken = default)
    {
        var lowered = username.ToLower();
        return WithEmojisAsync(dbContext.LocalUsers.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Username.ToLower() == lowered, cancellationToken), cancellationToken);
    }

    // Suspended accounts included, so their address stays taken; callers that sign in or reset check IsActive.
    public Task<LocalUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default)
        => dbContext.LocalUsers.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Email != null && x.Email == email, cancellationToken);

    // The emoji in their name and bio, for their actor and profile.
    private async Task<LocalUser?> WithEmojisAsync(Task<LocalUser?> query, CancellationToken cancellationToken)
    {
        var user = await query;
        await CustomEmojis.AttachAsync(dbContext, [user], cancellationToken);
        return user;
    }

    public async Task<LocalUser> CreateAsync(LocalUser user, CancellationToken cancellationToken = default)
    {
        // Every way an account is made (sign-up, the admin API, seeding) comes through here, so every
        // account can sign what it sends to other servers.
        UserKeys.EnsureFor(user);
        dbContext.LocalUsers.Add(user);
        await dbContext.SaveChangesAsync(cancellationToken);
        return user;
    }

    public async Task<LocalUser> UpdateAsync(LocalUser user, CancellationToken cancellationToken = default)
    {
        // Only what changed, for one read here: writing every column would undo what another request saved meanwhile.
        if (dbContext.Entry(user).State == EntityState.Detached)
        {
            dbContext.LocalUsers.Update(user);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await CustomEmojis.AttachAsync(dbContext, [user], cancellationToken);
        return user;
    }

    public async Task<IReadOnlyList<LocalUser>> ListAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.LocalUsers
            .IgnoreQueryFilters()
            .AsNoTracking()
            .OrderBy(x => x.Username)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }
}

