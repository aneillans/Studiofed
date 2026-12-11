using System.Data.Common;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Npgsql;
using Studiofed.Web.Options;

namespace Studiofed.Web.Import.Pixelfed;

/// <summary>
/// The import-pixelfed command: <c>dotnet Studiofed.Web.dll import-pixelfed --app-url https://pixelfed.example …</c>.
/// Runs with the same configuration as the server (database, storage, Federation:PublicBaseUrl) and exits.
/// </summary>
public static class PixelfedImportCommand
{
    public const string Name = "import-pixelfed";

    private const string Usage = """
        Usage: import-pixelfed --app-url <Pixelfed APP_URL> [options]

        The Pixelfed database connection string comes from the PIXELFED_DB environment variable, or --source.

          --app-url <url>          Pixelfed's APP_URL, such as https://pixelfed.example (required)
          --source <conn>          Connection string for Pixelfed's database (prefer PIXELFED_DB: arguments show in process lists)
          --source-type <type>     mysql (MySQL or MariaDB, the default) or postgres
          --media-dir <path>       Pixelfed's storage/app folder, when its files are on disk
          --media-url <url>        Base URL that Pixelfed's media paths sit under, such as a storage bucket's address
          --user <username>        Import only this account (repeat for more). With --posts-only,
                                   <pixelfed name>=<studiofed name> copies into an account with another name
          --posts-only             Copy only the named accounts' posts and public collections into existing
                                   Studiofed accounts, for people moving here from a Pixelfed server that stays up
          --dry-run                Read and check everything and report, without writing or fetching files
          --allow-domain-change    Import onto a different domain than Pixelfed used (follows are left out)
          --skip-renditions        Make images' smaller copies on first view instead of during the import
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
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PixelfedImportCommand).FullName!);
        var federation = provider.GetRequiredService<IOptions<FederationOptions>>().Value;
        var posts = provider.GetRequiredService<IOptions<PostOptions>>().Value;

        PixelfedData data;
        await using (var connection = Connect(parsed.SourceType, parsed.Source!))
        {
            Console.WriteLine($"Reading Pixelfed's database ({parsed.SourceType})…");
            data = await PixelfedSource.ReadAsync(connection, parsed.Users, cancellationToken, parsed.PostsOnly);
        }

        Console.WriteLine(parsed.PostsOnly
            ? $"Found {data.Users.Count} account(s), {data.Statuses.Count} status(es), {data.Media.Count} media file(s), {data.Collections.Count} collection(s)."
            : $"Found {data.Users.Count} account(s), {data.Statuses.Count} status(es), {data.Media.Count} media file(s), {data.Likes.Count} like(s), {data.Followers.Count} follow(s).");
        foreach (var missing in parsed.Users.Where(name => !data.Users.Any(x => string.Equals(x.Username, name, StringComparison.OrdinalIgnoreCase))))
        {
            Console.Error.WriteLine($"Pixelfed has no account named {missing}.");
        }

        if (data.Users.Count == 0)
        {
            Console.Error.WriteLine(parsed.Users.Count > 0 ? "None of the named accounts exist in Pixelfed." : "Pixelfed has no accounts to import.");
            return 1;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Studiofed-import");
        var files = new PixelfedFiles(http, parsed.AppUrl!, parsed.MediaDir, parsed.MediaUrl, Math.Max(posts.MaxFileBytes, PostOptions.MaxRequestBytes), logger);
        var importer = ActivatorUtilities.CreateInstance<PixelfedImporter>(provider);
        PixelfedImportReport report;
        try
        {
            report = await importer.RunAsync(data, files, new PixelfedImportOptions
            {
                AppUrl = parsed.AppUrl!,
                DryRun = parsed.DryRun,
                AllowDomainChange = parsed.AllowDomainChange,
                CreateRenditions = !parsed.SkipRenditions,
                PostsOnly = parsed.PostsOnly,
                Targets = parsed.Targets
            }, cancellationToken);
        }
        catch (PixelfedImportException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        Print(report, parsed.DryRun);
        if (parsed.PostsOnly)
        {
            Console.WriteLine();
            Console.WriteLine("Posts-only: the Pixelfed accounts (passwords, signing keys, profiles), comments, likes, boosts and follows stayed on Pixelfed.");
        }
        else if (!federation.PixelfedCompatibility)
        {
            Console.WriteLine();
            Console.WriteLine("Federation:PixelfedCompatibility is off. Turn it on so Pixelfed's addresses (/p/…, /f/inbox, /i/web/…, /storage/…) keep working.");
        }

        return report.Errors.Count > 0 ? 1 : 0;
    }

    private static DbConnection Connect(string sourceType, string connectionString) => sourceType switch
    {
        "postgres" => new NpgsqlConnection(connectionString),
        _ => new MySqlConnection(new MySqlConnectionStringBuilder(connectionString) { ConvertZeroDateTime = true }.ConnectionString)
    };

    private static void Print(PixelfedImportReport report, bool dryRun)
    {
        Console.WriteLine();
        if (report.Accounts.Count > 0)
        {
            Console.WriteLine("Copying into:");
            foreach (var (from, to) in report.Accounts)
            {
                Console.WriteLine($"  {from} → {to}");
            }
        }

        Console.WriteLine(dryRun ? "Dry run: nothing was written. It would import:" : "Imported:");
        Write(report.Imported);
        if (report.AlreadyThere.Count > 0)
        {
            Console.WriteLine("Already there from an earlier run:");
            Write(report.AlreadyThere);
        }

        if (report.Skipped.Count > 0)
        {
            Console.WriteLine("Skipped:");
            Write(report.Skipped);
        }

        foreach (var (title, lines) in new[] { ("Warnings:", report.Warnings), ("Errors (run the import again to retry these):", report.Errors) })
        {
            if (lines.Count == 0)
            {
                continue;
            }

            Console.WriteLine(title);
            foreach (var line in lines)
            {
                Console.WriteLine($"  - {line}");
            }
        }

        static void Write(SortedDictionary<string, int> counts)
        {
            if (counts.Count == 0)
            {
                Console.WriteLine("  (nothing)");
            }

            foreach (var (key, count) in counts)
            {
                Console.WriteLine($"  {key}: {count}");
            }
        }
    }

    public sealed class Arguments
    {
        public string? AppUrl { get; set; }
        public string? Source { get; set; }
        public string SourceType { get; set; } = "mysql";
        public string? MediaDir { get; set; }
        public string? MediaUrl { get; set; }
        public List<string> Users { get; } = [];

        /// <summary>With --posts-only, the Studiofed account for a Pixelfed username given as name=other.</summary>
        public Dictionary<string, string> Targets { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool PostsOnly { get; set; }
        public bool DryRun { get; set; }
        public bool AllowDomainChange { get; set; }
        public bool SkipRenditions { get; set; }
        public bool Help { get; set; }
    }

    public static bool TryParse(string[] args, out Arguments parsed, out string problem)
    {
        parsed = new Arguments { Source = Environment.GetEnvironmentVariable("PIXELFED_DB") };
        problem = string.Empty;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--help" or "-h":
                    parsed.Help = true;
                    return true;
                case "--dry-run":
                    parsed.DryRun = true;
                    continue;
                case "--allow-domain-change":
                    parsed.AllowDomainChange = true;
                    continue;
                case "--skip-renditions":
                    parsed.SkipRenditions = true;
                    continue;
                case "--posts-only":
                    parsed.PostsOnly = true;
                    continue;
            }

            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                problem = $"{arg} needs a value.";
                return false;
            }

            var value = args[++i];
            switch (arg)
            {
                case "--app-url": parsed.AppUrl = value; break;
                case "--source": parsed.Source = value; break;
                case "--source-type": parsed.SourceType = value.ToLowerInvariant(); break;
                case "--media-dir": parsed.MediaDir = value; break;
                case "--media-url": parsed.MediaUrl = value; break;
                case "--user":
                    var parts = value.Split('=', 2, StringSplitOptions.TrimEntries);
                    if (parts.Any(x => x.Length == 0))
                    {
                        problem = $"--user {value}: give a name, or <pixelfed name>=<studiofed name>.";
                        return false;
                    }

                    parsed.Users.Add(parts[0]);
                    if (parts.Length == 2)
                    {
                        parsed.Targets[parts[0]] = parts[1];
                    }

                    break;
                default:
                    problem = $"Unknown option {arg}.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(parsed.AppUrl))
        {
            problem = "--app-url is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Source))
        {
            problem = "Give Pixelfed's database connection string in PIXELFED_DB (or --source).";
            return false;
        }

        if (parsed.PostsOnly && parsed.Users.Count == 0)
        {
            problem = "--posts-only copies named accounts: give each with --user.";
            return false;
        }

        if (!parsed.PostsOnly && parsed.Targets.Count > 0)
        {
            problem = "--user <name>=<other> only works with --posts-only: a full import keeps each account's username.";
            return false;
        }

        if (parsed.SourceType is not ("mysql" or "postgres"))
        {
            problem = "--source-type must be mysql or postgres.";
            return false;
        }

        return true;
    }
}
