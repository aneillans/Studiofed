using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Services;

namespace Studiofed.Web.Commands;

/// <summary>
/// The prune-remote-account command: <c>dotnet Studiofed.Web.dll prune-remote-account --account bob@server.example</c>.
/// Removes a stored remote account its own server no longer has, for servers that answer 404 rather than 410 for a
/// deleted account, as Pixelfed does.
/// </summary>
public static class PruneRemoteAccountCommand
{
    public const string Name = "prune-remote-account";

    private const string Usage = """
        Usage: prune-remote-account --account <user@server> ... [--dry-run]

        Removes remote accounts stored here, with their posts, follows, comments, likes and boosts. Each account's
        server is asked first: one that's still there, or whose server can't be reached, is kept.

          --account <user@server>   The account. Repeat for more
          --dry-run                 Ask the server and print what would be removed, without removing it
        """;

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken cancellationToken = default)
    {
        var dryRun = false;
        var accounts = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--account" when i + 1 < args.Length:
                    accounts.Add(args[++i].Trim().TrimStart('@').ToLowerInvariant());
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

        if (accounts.Count == 0)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var kept = false;
        foreach (var account in accounts.Distinct())
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var remoteActors = scope.ServiceProvider.GetRequiredService<IRemoteActors>();

            // More than one when an account was deleted and made again under another id.
            var actors = await db.RemoteActors.Where(x => x.Username.ToLower() + "@" + x.Domain == account).ToListAsync(cancellationToken);
            if (actors.Count == 0)
            {
                Console.WriteLine($"not stored here: {account}");
                kept = true;
            }

            foreach (var actor in actors)
            {
                if (!await remoteActors.IsGoneAsync(actor.Uri, cancellationToken))
                {
                    Console.WriteLine($"kept: {account}: still on its server, or the server can't be reached ({actor.Uri})");
                    kept = true;
                    continue;
                }

                var posts = await db.RemotePosts.CountAsync(x => x.RemoteActorId == actor.Id, cancellationToken);
                var following = await db.RemoteFollows.CountAsync(x => x.RemoteActorId == actor.Id, cancellationToken);
                var followers = await db.FollowRequests.CountAsync(x => x.RemoteActorId == actor.Uri, cancellationToken);
                if (!dryRun)
                {
                    await RemoteActors.RemoveAsync(db, actor, cancellationToken);
                }

                Console.WriteLine($"{(dryRun ? "would remove" : "removed")}: {account}: {posts} posts, followed by {following} here, following {followers} here ({actor.Uri})");
            }
        }

        if (dryRun)
        {
            Console.WriteLine("Dry run: nothing was removed.");
        }

        return kept ? 1 : 0;
    }
}
