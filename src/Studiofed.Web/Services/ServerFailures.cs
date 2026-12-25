using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// Which servers can't be reached. As on Mastodon, one that has failed on <see cref="MaxDays"/> different days gets
/// nothing more, except Follows, until a delivery to it succeeds or it sends something signed. Not every server can be
/// told from what it sends, as its inboxes can be on another host, so each day it's tried until a delivery fails.
/// </summary>
public sealed class ServerFailures(AppDbContext db)
{
    public const int MaxDays = 7;

    public Task<bool> IsUnavailableAsync(string inbox, CancellationToken cancellationToken = default)
    {
        var host = PostgresFederationMonitor.HostOf(inbox);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return db.ServerFailures.AnyAsync(x => x.Host == host && x.Days >= MaxDays && x.LastDay >= today, cancellationToken);
    }

    /// <summary>Counts today against the inbox's server, once.</summary>
    public async Task FailedAsync(string inbox, CancellationToken cancellationToken = default)
    {
        var host = PostgresFederationMonitor.HostOf(inbox);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (db.Database.IsNpgsql())
        {
            // Several deliveries to one server can fail at once, on any replica.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "ServerFailures" AS f ("Host", "Days", "LastDay") VALUES ({host}, 1, {today})
                ON CONFLICT ("Host") DO UPDATE SET "Days" = f."Days" + 1, "LastDay" = {today} WHERE f."LastDay" < {today}
                """, cancellationToken);
            return;
        }

        var row = await db.ServerFailures.FirstOrDefaultAsync(x => x.Host == host, cancellationToken);
        if (row is null)
        {
            row = new ServerFailure { Host = host };
            db.ServerFailures.Add(row);
        }

        if (row.LastDay < today)
        {
            (row.Days, row.LastDay) = (row.Days + 1, today);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Lets the inbox's server be tried again. The caller saves.</summary>
    public static async Task ForgetAsync(AppDbContext db, string? inbox, CancellationToken cancellationToken = default)
    {
        var host = PostgresFederationMonitor.HostOf(inbox);
        if (db.Database.IsNpgsql())
        {
            // Not by loading it, as it can be removed meanwhile, which would make the caller's save fail.
            await db.ServerFailures.Where(x => x.Host == host).ExecuteDeleteAsync(cancellationToken);
            return;
        }

        db.ServerFailures.RemoveRange(await db.ServerFailures.Where(x => x.Host == host).ToListAsync(cancellationToken));
    }

    /// <summary>The servers with these inboxes can be reached.</summary>
    public async Task WorksAsync(IEnumerable<string?> inboxes, CancellationToken cancellationToken = default)
    {
        var hosts = inboxes.Where(x => !string.IsNullOrEmpty(x)).Select(PostgresFederationMonitor.HostOf).Distinct().ToList();
        // Nearly always there's nothing to remove, so that's only read.
        if (!await db.ServerFailures.AnyAsync(x => hosts.Contains(x.Host), cancellationToken))
        {
            return;
        }

        if (db.Database.IsNpgsql())
        {
            await db.ServerFailures.Where(x => hosts.Contains(x.Host)).ExecuteDeleteAsync(cancellationToken);
            return;
        }

        db.ServerFailures.RemoveRange(await db.ServerFailures.Where(x => hosts.Contains(x.Host)).ToListAsync(cancellationToken));
        await db.SaveChangesAsync(cancellationToken);
    }
}
