using System.Globalization;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Import.Pixelfed;

/// <summary>
/// The update-pixelfed-copies command, run once after the domain points at Studiofed:
/// <c>dotnet Studiofed.Web.dll update-pixelfed-copies</c>. See <see cref="PixelfedCopyUpdater"/>.
/// </summary>
public static class PixelfedCopyUpdateCommand
{
    public const string Name = "update-pixelfed-copies";

    private const string Usage = """
        Usage: update-pixelfed-copies [options]

        Run once, after the domain points at Studiofed. Queues an Update of every imported post for the servers that
        follow its author, so they replace the image links they kept from Pixelfed with Studiofed's. The running
        server sends them.

          --user <username>     Only this account's posts (repeat for more)
          --interval <seconds>  Time between one post's deliveries and the next (default 2)
          --dry-run             Count what would be sent, without queuing anything
          --skip-check          Don't check first that the domain already serves Studiofed's images
        """;

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken cancellationToken = default)
    {
        if (!TryParse(args, out var parsed, out var problem))
        {
            Console.Error.WriteLine(problem);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Usage);
            return 2;
        }

        if (parsed.Help)
        {
            Console.WriteLine(Usage);
            return 0;
        }

        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;
        var baseUrl = provider.GetRequiredService<IOptions<FederationOptions>>().Value.PublicBaseUrl;

        if (!parsed.SkipCheck && !parsed.DryRun)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Studiofed-import");
            if (await CheckServingAsync(provider.GetRequiredService<AppDbContext>(), http, baseUrl, cancellationToken) is { } notServing)
            {
                Console.Error.WriteLine(notServing);
                return 2;
            }
        }

        try
        {
            var report = await ActivatorUtilities.CreateInstance<PixelfedCopyUpdater>(provider).RunAsync(new PixelfedCopyUpdateOptions
            {
                Users = parsed.Users,
                Interval = parsed.Interval,
                DryRun = parsed.DryRun
            }, cancellationToken);

            Console.WriteLine(parsed.DryRun
                ? $"Would queue {report.Deliveries} deliveries for {report.Posts} post(s), spread over {report.Spread:g}."
                : $"Queued {report.Deliveries} deliveries for {report.Posts} post(s), spread over {report.Spread:g}. The running server sends them.");
            return 0;
        }
        catch (PixelfedImportException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    /// <summary>
    /// Fetches one imported image at the public address. Before the cut-over that address is still Pixelfed, which
    /// doesn't have it: followers' servers would then fail to fetch the new links (Mastodon would show the image as
    /// missing). Returns the problem, or null when Studiofed answers.
    /// </summary>
    public static async Task<string?> CheckServingAsync(AppDbContext db, HttpClient http, string? baseUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var root))
        {
            return "Set Federation:PublicBaseUrl to the address Studiofed now serves.";
        }

        var sample = await db.ImagePosts.AsNoTracking()
            .Where(x => x.LegacyUri != null && (x.Visibility == PostVisibility.Public || x.Visibility == PostVisibility.Unlisted))
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (sample is null)
        {
            return null;
        }

        var url = new Uri(root, MediaUrls.Post(sample.Value));
        try
        {
            using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url), cancellationToken);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.Ordinal) == true)
            {
                return null;
            }

            return $"{url} answered {(int)response.StatusCode} rather than with the image. Point the domain at Studiofed first (or pass --skip-check if this machine can't reach its public address).";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return $"Could not fetch {url} ({ex.Message}). Point the domain at Studiofed first (or pass --skip-check if this machine can't reach its public address).";
        }
    }

    public sealed class Arguments
    {
        public List<string> Users { get; } = [];
        public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(2);
        public bool DryRun { get; set; }
        public bool SkipCheck { get; set; }
        public bool Help { get; set; }
    }

    public static bool TryParse(string[] args, out Arguments parsed, out string problem)
    {
        parsed = new Arguments();
        problem = string.Empty;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dry-run": parsed.DryRun = true; break;
                case "--skip-check": parsed.SkipCheck = true; break;
                case "--help" or "-h": parsed.Help = true; break;
                case "--user" or "--interval":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        problem = $"{args[i]} needs a value.";
                        return false;
                    }

                    var value = args[++i];
                    if (args[i - 1] == "--user")
                    {
                        parsed.Users.Add(value);
                    }
                    else if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 0 and <= 3600)
                    {
                        parsed.Interval = TimeSpan.FromSeconds(seconds);
                    }
                    else
                    {
                        problem = "--interval must be a number of seconds from 0 to 3600.";
                        return false;
                    }

                    break;
                default:
                    problem = $"Unknown option {args[i]}.";
                    return false;
            }
        }

        return true;
    }
}
