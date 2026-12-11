using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Commands;

/// <summary>
/// The follow-accounts command: <c>dotnet Studiofed.Web.dll follow-accounts --user name --file accounts.txt</c>.
/// Has one account here follow a list of accounts, as if they'd pressed Follow on each: a Follow is queued for each
/// remote account (the running server sends it) and local follows apply at once. For bringing the accounts someone
/// followed elsewhere along when they move, without the old account having to move.
/// </summary>
public static class FollowAccountsCommand
{
    public const string Name = "follow-accounts";

    private const string Usage = """
        Usage: follow-accounts --user <username> (--account <who> ... | --file <path>) [--dry-run]

        Has the account here follow each listed account, as pressing Follow would. Remote accounts get a Follow
        (sent by the running server; those that approve followers by hand show as pending until they do). Accounts
        already followed or requested are left as they are.

          --user <username>   The account here that follows
          --account <who>     An actor URL (https://server/users/name) or handle (name@server). Repeat for more
          --file <path>       A file of accounts, one per line (blank lines and lines starting with # are skipped)
          --dry-run           Look each account up and report, without following
        """;

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken cancellationToken = default)
    {
        string? user = null;
        var accounts = new List<string>();
        var dryRun = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--user" when i + 1 < args.Length:
                    user = args[++i].Trim().TrimStart('@');
                    break;
                case "--account" when i + 1 < args.Length:
                    accounts.Add(args[++i].Trim());
                    break;
                case "--file" when i + 1 < args.Length:
                    var path = args[++i];
                    if (!File.Exists(path))
                    {
                        Console.Error.WriteLine($"No file at {path}.");
                        return 2;
                    }

                    accounts.AddRange(File.ReadAllLines(path).Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#')));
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

        if (string.IsNullOrEmpty(user) || accounts.Count == 0)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var follows = scope.ServiceProvider.GetRequiredService<IFollows>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<FederationOptions>>().Value;

        var viewer = await db.LocalUsers.FirstOrDefaultAsync(x => x.Username.ToLower() == user.ToLower(), cancellationToken);
        if (viewer is null || !viewer.IsActive)
        {
            Console.Error.WriteLine($"No active account named {user} here.");
            return 1;
        }

        if (!Uri.TryCreate(options.PublicBaseUrl, UriKind.Absolute, out var baseUrl))
        {
            Console.Error.WriteLine("Federation:PublicBaseUrl must be set: follows carry this server's address.");
            return 1;
        }

        // Follows build this server's addresses from the request, as when someone presses Follow.
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Scheme = baseUrl.Scheme;
        context.Request.Host = new HostString(baseUrl.Authority);
        var request = context.Request;

        var counts = new SortedDictionary<string, int>();
        void Count(string outcome) => counts[outcome] = counts.GetValueOrDefault(outcome) + 1;

        foreach (var account in accounts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            FollowTarget? target;
            try
            {
                target = await follows.ResolveAsync(account, request, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                target = null;
            }

            if (target is null)
            {
                Console.WriteLine($"  not found: {account}");
                Count("not found");
                continue;
            }

            if (target.Local?.Id == viewer.Id)
            {
                Count("self, skipped");
                continue;
            }

            var before = await follows.StateAsync(viewer.Id, target, cancellationToken);
            if (before != FollowState.None)
            {
                Count($"already {before.ToString().ToLowerInvariant()}");
                continue;
            }

            if (dryRun)
            {
                Count("would follow");
                continue;
            }

            try
            {
                var state = await follows.FollowAsync(request, viewer, target, cancellationToken);
                Count(state == FollowState.Following ? "following" : "requested");
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException)
            {
                Console.WriteLine($"  failed: {account}: {ex.Message}");
                Count("failed");
            }
        }

        Console.WriteLine(dryRun ? $"Dry run for {viewer.Username}: nothing was followed." : $"Follows for {viewer.Username}:");
        foreach (var (outcome, count) in counts)
        {
            Console.WriteLine($"  {outcome}: {count}");
        }

        if (!dryRun && counts.GetValueOrDefault("requested") > 0)
        {
            Console.WriteLine("Requested follows are queued; the running server sends them, and they turn into follows as each server accepts.");
        }

        return 0;
    }
}
