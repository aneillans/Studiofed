using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Services;

namespace Studiofed.Web.Commands;

/// <summary>
/// The refresh-remote-profiles command: <c>dotnet Studiofed.Web.dll refresh-remote-profiles --all</c>, like Mastodon's
/// <c>tootctl accounts refresh</c>. Fetches stored remote accounts again now, rather than at their next activity.
/// </summary>
public static class RefreshRemoteProfilesCommand
{
    public const string Name = "refresh-remote-profiles";

    // Each server is asked for one profile at a time, so this is also how many servers are asked at once.
    private const int ServersAtOnce = 5;

    private const string Usage = """
        Usage: refresh-remote-profiles (--all | --account <user@server> ... | --domain <server> ...) [--dry-run]

        Fetches the profiles of remote accounts stored here again: name, bio, avatar, custom emoji, keys and
        addresses. An account whose server says it's gone (HTTP 410) is removed, with its posts, follows, comments,
        likes and boosts; one that can't be fetched is left as it is. Accounts on suspended servers are skipped.

          --all                     Every remote account
          --account <user@server>   One account. Repeat for more
          --domain <server>         Every account from a server. Repeat for more
          --dry-run                 List the accounts, without fetching them
        """;

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken cancellationToken = default)
    {
        var all = false;
        var dryRun = false;
        var accounts = new HashSet<string>(StringComparer.Ordinal);
        var domains = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--all":
                    all = true;
                    break;
                case "--account" when i + 1 < args.Length:
                    accounts.Add(args[++i].Trim().TrimStart('@').ToLowerInvariant());
                    break;
                case "--domain" when i + 1 < args.Length:
                    domains.Add(args[++i].Trim().ToLowerInvariant());
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete option: {args[i]}");
                    Console.Error.WriteLine();
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }

        if (all == (accounts.Count + domains.Count > 0))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        List<Profile> profiles;
        var suspended = new HashSet<string>(StringComparer.Ordinal);
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            profiles = await db.RemoteActors.AsNoTracking()
                .Where(x => all || domains.Contains(x.Domain) || accounts.Contains(x.Username.ToLower() + "@" + x.Domain))
                .OrderBy(x => x.Domain).ThenBy(x => x.Username)
                .Select(x => new Profile(x.Uri, x.Username, x.Domain))
                .ToListAsync(cancellationToken);
            foreach (var domain in profiles.Select(x => x.Domain).Distinct())
            {
                if (await DomainBlocks.IsSuspendedAsync(db, domain, cancellationToken))
                {
                    suspended.Add(domain);
                }
            }
        }

        var missing = accounts.Except(profiles.Select(x => $"{x.Username.ToLowerInvariant()}@{x.Domain}"))
            .Concat(domains.Except(profiles.Select(x => x.Domain)))
            .ToList();
        foreach (var name in missing)
        {
            Console.WriteLine($"not stored here: {name}");
        }

        var due = profiles.Where(x => !suspended.Contains(x.Domain)).ToList();
        var refreshed = 0;
        var gone = 0;
        var failed = 0;
        if (dryRun)
        {
            due.ForEach(x => Console.WriteLine($"would refresh: {x.Handle}"));
        }
        else
        {
            var servers = due.GroupBy(x => x.Domain);
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = ServersAtOnce, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(servers, parallel, async (server, token) =>
            {
                foreach (var profile in server)
                {
                    var (outcome, error) = await RefreshAsync(services, profile, token);
                    switch (outcome)
                    {
                        case Outcome.Refreshed:
                            Interlocked.Increment(ref refreshed);
                            break;
                        case Outcome.Gone:
                            Interlocked.Increment(ref gone);
                            Console.WriteLine($"gone, removed: {profile.Handle}");
                            break;
                        default:
                            Interlocked.Increment(ref failed);
                            Console.WriteLine($"failed: {profile.Handle}: {error}");
                            break;
                    }
                }
            });
        }

        Console.WriteLine(dryRun
            ? $"Dry run: {due.Count} to refresh, {profiles.Count - due.Count} on suspended servers."
            : $"Refreshed {refreshed}, removed {gone} gone, failed {failed}, skipped {profiles.Count - due.Count} on suspended servers.");
        return failed + missing.Count > 0 ? 1 : 0;
    }

    // A scope each, so one that fails to save leaves nothing for the next.
    private static async Task<(Outcome Outcome, string? Error)> RefreshAsync(IServiceProvider services, Profile profile, CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        var started = DateTimeOffset.UtcNow;
        try
        {
            // The stored actor comes back unchanged when its server doesn't answer with a usable one, and not at all
            // when it was removed because its server says it's gone.
            var actor = await scope.ServiceProvider.GetRequiredService<IRemoteActors>().GetAsync(profile.Uri, refresh: true, cancellationToken);
            return actor is null ? (Outcome.Gone, null)
                : actor.FetchedUtc >= started ? (Outcome.Refreshed, null)
                : (Outcome.Failed, "couldn't be fetched");
        }
        catch (DbUpdateException ex)
        {
            return (Outcome.Failed, ex.InnerException?.Message ?? ex.Message);
        }
    }

    private enum Outcome
    {
        Refreshed,
        Gone,
        Failed
    }

    private sealed record Profile(string Uri, string Username, string Domain)
    {
        public string Handle => $"{Username}@{Domain}";
    }
}
