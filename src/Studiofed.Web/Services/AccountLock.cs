using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>Changes to how an account is signed in to, one at a time.</summary>
public static class AccountLock
{
    /// <summary>
    /// Runs <paramref name="change"/> on the account as it is now, with other changes to it held back until it's saved.
    /// It checks again whatever was decided from an earlier read, and saves its own changes. An error from it is
    /// returned, with nothing saved. Unsaved changes to <paramref name="user"/> made before are lost.
    /// </summary>
    public static async Task<string?> RunAsync(AppDbContext db, LocalUser user, Func<Task<string?>> change, CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (transaction is not null)
        {
            await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "LocalUsers" WHERE "Id" = {user.Id} FOR UPDATE""", cancellationToken);
        }

        await db.Entry(user).ReloadAsync(cancellationToken);
        if (await change() is { } error)
        {
            return error;
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return null;
    }
}
