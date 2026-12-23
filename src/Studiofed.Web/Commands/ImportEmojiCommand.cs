using Studiofed.Web.Services;

namespace Studiofed.Web.Commands;

/// <summary>The import-emoji command: <c>dotnet Studiofed.Web.dll import-emoji pack.tar.gz</c>, like Mastodon's <c>tootctl emoji import</c>.</summary>
public static class ImportEmojiCommand
{
    public const string Name = "import-emoji";

    private const string Usage = """
        Usage: import-emoji <path> [--prefix <text>] [--suffix <text>] [--category <name>] [--overwrite] [--unlisted]

        Imports custom emoji from a .tar.gz of PNG, GIF and WebP images, each named after its shortcode. Shortcodes
        already in use are skipped.

          --prefix <text>     Put before every shortcode
          --suffix <text>     Put after every shortcode
          --category <name>   The picker heading to put them under
          --overwrite         Replace emoji that are already here
          --unlisted          Keep them out of the picker; they still work when typed
        """;

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken cancellationToken = default)
    {
        string? path = null;
        var import = new EmojiImportOptions();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--prefix" when i + 1 < args.Length:
                    import = import with { Prefix = args[++i] };
                    break;
                case "--suffix" when i + 1 < args.Length:
                    import = import with { Suffix = args[++i] };
                    break;
                case "--category" when i + 1 < args.Length:
                    import = import with { Category = args[++i] };
                    break;
                case "--overwrite":
                    import = import with { Overwrite = true };
                    break;
                case "--unlisted":
                    import = import with { Unlisted = true };
                    break;
                case var value when path is null && !value.StartsWith("--", StringComparison.Ordinal):
                    path = value;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete option: {args[i]}");
                    Console.Error.WriteLine();
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }

        if (path is null)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"No file at {path}.");
            return 2;
        }

        using var scope = services.CreateScope();
        await using var archive = File.OpenRead(path);
        EmojiImportResult result;
        try
        {
            result = await scope.ServiceProvider.GetRequiredService<CustomEmojis>().ImportAsync(archive, import, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            Console.Error.WriteLine($"{path} isn't a readable .tar.gz: {ex.Message}");
            return 1;
        }

        foreach (var failure in result.Failed)
        {
            Console.Error.WriteLine($"Failed: {failure}");
        }

        Console.WriteLine($"Imported {result.Imported}, skipped {result.Skipped}, failed {result.Failed.Count}.");
        return result.Failed.Count == 0 ? 0 : 1;
    }
}
