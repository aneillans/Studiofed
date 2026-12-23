using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Services;

namespace Studiofed.Web.Commands;

/// <summary>
/// The refresh-remote-posts command: <c>dotnet Studiofed.Web.dll refresh-remote-posts --all</c>. Fetches stored remote
/// posts from their own servers again and applies them as edits, as refresh-remote-profiles does for accounts: for
/// posts stored before something new was kept from them (their mentions, say), or stored wrong.
/// </summary>
public static class RefreshRemotePostsCommand
{
    public const string Name = "refresh-remote-posts";

    // Each server is asked for one post at a time, so this is also how many servers are asked at once.
    private const int ServersAtOnce = 5;

    private const string Usage = """
        Usage: refresh-remote-posts (--all | --post <uri> ... | --account <user@server> ... | --domain <server> ...) [--dry-run]

        Fetches remote posts stored here from their own servers again and applies each as an edit: text, mentions,
        tags, content warning, licence and media. A post its server says is gone, or that's no longer a photo post
        that can be shown here, is removed; one that can't be fetched is left as it is. Posts on suspended servers
        are skipped.

          --all                     Every stored remote post
          --post <uri>              One post, by its ActivityPub id. Repeat for more
          --account <user@server>   Every post by an account. Repeat for more
          --domain <server>         Every post by accounts on a server. Repeat for more
          --dry-run                 List the posts, without fetching them
        """;

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken cancellationToken = default)
    {
        var all = false;
        var dryRun = false;
        var posts = new HashSet<string>(StringComparer.Ordinal);
        var accounts = new HashSet<string>(StringComparer.Ordinal);
        var domains = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--all":
                    all = true;
                    break;
                case "--post" when i + 1 < args.Length:
                    posts.Add(args[++i].Trim());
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

        if (all == (posts.Count + accounts.Count + domains.Count > 0))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        List<Stored> stored;
        var suspended = new HashSet<string>(StringComparer.Ordinal);
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            stored = await db.RemotePosts.AsNoTracking()
                .Where(x => all || posts.Contains(x.Uri) || domains.Contains(x.RemoteActor!.Domain)
                    || accounts.Contains(x.RemoteActor!.Username.ToLower() + "@" + x.RemoteActor.Domain))
                .OrderBy(x => x.RemoteActor!.Domain).ThenBy(x => x.PublishedUtc)
                .Select(x => new Stored(x.Uri, x.RemoteActor!.Username + "@" + x.RemoteActor.Domain, x.RemoteActor.Domain))
                .ToListAsync(cancellationToken);
            foreach (var domain in stored.Select(x => x.Domain).Distinct())
            {
                if (await DomainBlocks.IsSuspendedAsync(db, domain, cancellationToken))
                {
                    suspended.Add(domain);
                }
            }
        }

        var missing = posts.Except(stored.Select(x => x.Uri))
            .Concat(accounts.Except(stored.Select(x => x.Account.ToLowerInvariant())))
            .Concat(domains.Except(stored.Select(x => x.Domain)))
            .ToList();
        foreach (var name in missing)
        {
            Console.WriteLine($"no posts stored here: {name}");
        }

        var due = stored.Where(x => !suspended.Contains(x.Domain)).ToList();
        var refreshed = 0;
        var removed = 0;
        var failed = 0;
        if (dryRun)
        {
            due.ForEach(x => Console.WriteLine($"would refresh: {x.Uri} ({x.Account})"));
        }
        else
        {
            var servers = due.GroupBy(x => x.Domain);
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = ServersAtOnce, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(servers, parallel, async (server, token) =>
            {
                foreach (var post in server)
                {
                    var result = await RefreshAsync(services, post.Uri, token);
                    switch (result.Outcome)
                    {
                        case RefreshPostOutcome.Refreshed:
                            Interlocked.Increment(ref refreshed);
                            break;
                        case RefreshPostOutcome.Removed:
                            Interlocked.Increment(ref removed);
                            Console.WriteLine($"removed: {post.Uri}: {result.Reason}");
                            break;
                        case RefreshPostOutcome.NotStored:
                            // Removed since it was listed, by a Delete arriving meanwhile.
                            break;
                        default:
                            Interlocked.Increment(ref failed);
                            Console.WriteLine($"failed: {post.Uri}: {result.Reason}");
                            break;
                    }
                }
            });
        }

        Console.WriteLine(dryRun
            ? $"Dry run: {due.Count} to refresh, {stored.Count - due.Count} on suspended servers."
            : $"Refreshed {refreshed}, removed {removed}, failed {failed}, skipped {stored.Count - due.Count} on suspended servers.");
        return failed + missing.Count > 0 ? 1 : 0;
    }

    // A scope each, so one that fails to save leaves nothing for the next.
    private static async Task<RefreshPostResult> RefreshAsync(IServiceProvider services, string uri, CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        try
        {
            return await scope.ServiceProvider.GetRequiredService<IRemotePosts>().RefreshAsync(uri, cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or HttpRequestException or TaskCanceledException or InvalidOperationException && !cancellationToken.IsCancellationRequested)
        {
            return new RefreshPostResult(RefreshPostOutcome.Failed, ex.GetBaseException().Message);
        }
    }

    private sealed record Stored(string Uri, string Account, string Domain);
}
