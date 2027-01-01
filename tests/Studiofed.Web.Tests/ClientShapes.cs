using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Studiofed.Web.Tests;

/// <summary>
/// The fields @studiofed/client's types say the API answers, in tests/Studiofed.Client.Tests/shapes.json. The library's
/// tests check its types against the same file, so a field can't be added, renamed or removed on one side alone.
/// </summary>
internal static class ClientShapes
{
    private static readonly Dictionary<string, string[]> Shapes = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(Path()))!;

    /// <summary>Checks an answer has exactly the fields of the client's type <paramref name="name"/>.</summary>
    public static void Matches(string name, JsonElement answer)
        => Assert.Equal(Shapes[name], answer.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal));

    private static string Path([CallerFilePath] string here = "")
        => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(here)!, "..", "Studiofed.Client.Tests", "shapes.json");
}
