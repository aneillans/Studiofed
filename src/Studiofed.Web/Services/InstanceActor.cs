using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

/// <summary>
/// The server's own actor at /actor, as on Mastodon: an Application named after the domain, with its own key.
/// It signs what no person sends: fetches of remote actors (servers in secure mode refuse unsigned ones) and
/// the Accept to a relay that follows the instance.
/// </summary>
public interface IInstanceActor
{
    Task<InstanceKey> GetKeyAsync(CancellationToken cancellationToken = default);
}

public sealed class InstanceActor(AppDbContext db) : IInstanceActor
{
    public const string Path = "/actor";

    /// <summary>FederatedActivity.Username for activities the instance actor sends. '@' can't appear in a username.</summary>
    public const string ActivityUsername = "@instance";

    public async Task<InstanceKey> GetKeyAsync(CancellationToken cancellationToken = default)
    {
        var key = await db.InstanceKeys.AsNoTracking().FirstOrDefaultAsync(x => x.Id == InstanceKey.SingletonId, cancellationToken);
        if (key is not null)
        {
            return key;
        }

        var (publicKeyPem, privateKeyPem) = UserKeys.Generate();
        key = new InstanceKey { PublicKeyPem = publicKeyPem, PrivateKeyPem = privateKeyPem };
        db.InstanceKeys.Add(key);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return key;
        }
        catch (DbUpdateException)
        {
            // Another request made it first: use theirs.
            db.Entry(key).State = EntityState.Detached;
            return await db.InstanceKeys.AsNoTracking().FirstAsync(x => x.Id == InstanceKey.SingletonId, cancellationToken);
        }
    }
}
