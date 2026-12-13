using Studiofed.Web.Services;

namespace Studiofed.Web.Commands;

/// <summary>
/// The fetch-posts command: <c>dotnet Studiofed.Web.dll fetch-posts --post https://server/notes/1</c>.
/// Fetches remote posts from their own servers and keeps them, as a relay delivery would, reporting what was parsed
/// and why a post was turned down or failed to save. For checking, and recovering, posts that went missing.
/// </summary>
public static class FetchPostsCommand
{
    public const string Name = "fetch-posts";

    private const string Usage = """
        Usage: fetch-posts (--post <uri> ... | --file <path>) [--dry-run]

        Fetches each post from its own server and keeps it, as a relay delivery would: public posts are kept for the
        federated timeline; unlisted ones only from an account someone here follows. Posts already stored are left
        as they are. Prints what was parsed (author, published time, visibility, media) and why a post wasn't kept.

          --post <uri>    A post's ActivityPub id. Repeat for more
          --file <path>   A file of post ids, one per line (blank lines and lines starting with # are skipped)
          --dry-run       Fetch and parse each post and report, without saving
        """;

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken cancellationToken = default)
    {
        var posts = new List<string>();
        var dryRun = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--post" when i + 1 < args.Length:
                    posts.Add(args[++i].Trim());
                    break;
                case "--file" when i + 1 < args.Length:
                    var path = args[++i];
                    if (!File.Exists(path))
                    {
                        Console.Error.WriteLine($"No file at {path}.");
                        return 2;
                    }

                    posts.AddRange(File.ReadAllLines(path).Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#')));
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

        if (posts.Count == 0)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var failed = false;
        foreach (var uri in posts.Distinct(StringComparer.Ordinal))
        {
            // A scope per post, so one that fails to save leaves nothing behind for the next.
            using var scope = services.CreateScope();
            var remotePosts = scope.ServiceProvider.GetRequiredService<IRemotePosts>();

            FetchPostResult result;
            try
            {
                result = await remotePosts.FetchAsync(uri, dryRun, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                result = new FetchPostResult(FetchPostOutcome.Failed, ex.Message, null);
            }

            Console.WriteLine(Describe(uri, result));
            failed |= result.Outcome == FetchPostOutcome.Failed;
        }

        if (dryRun)
        {
            Console.WriteLine("Dry run: nothing was saved.");
        }

        return failed ? 1 : 0;
    }

    public static string Describe(string uri, FetchPostResult result)
    {
        var outcome = result.Outcome switch
        {
            FetchPostOutcome.AlreadyStored => "already stored",
            FetchPostOutcome.Stored => "stored",
            FetchPostOutcome.WouldStore => "would store",
            FetchPostOutcome.Rejected => "not kept",
            _ => "failed"
        };
        var line = result.Reason is null ? $"{outcome}: {uri}" : $"{outcome}: {uri}: {result.Reason}";
        if (result.Post is { } post)
        {
            var media = string.Join(", ", post.Media.GroupBy(x => x.Kind).Select(x => $"{x.Count()} {x.Key.ToString().ToLowerInvariant()}"));
            line += $"{Environment.NewLine}  published {post.PublishedUtc:O}, {post.Visibility.ToString().ToLowerInvariant()}, {(media.Length == 0 ? "no media" : media)}"
                + (post.RelayedUtc is null ? string.Empty : ", relayed");
        }

        return line;
    }
}
