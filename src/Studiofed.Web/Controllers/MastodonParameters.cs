using System.Text.Json;
using System.Text.RegularExpressions;

namespace Studiofed.Web.Controllers;

/// <summary>
/// A Mastodon API request's parameters, which apps send as a form or as JSON. Arrays (<c>media_ids[]</c>) are joined
/// with spaces, a nested object's fields are named as a form names them (<c>source[sensitive]</c>), and
/// <c>media_attributes</c> is read as a list of ids with their descriptions.
/// </summary>
internal sealed partial record MastodonParameters(Dictionary<string, string?> Values, List<(string Id, string? Description)> MediaAttributes, IFormFileCollection? Files)
{
    public static async Task<MastodonParameters> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var attributes = new List<(string Id, string? Description)>();
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(cancellationToken);
            var byIndex = new SortedDictionary<int, (string? Id, string? Description)>();
            var unnumbered = new List<(string? Id, string? Description)>();
            foreach (var (key, value) in form)
            {
                if (MediaAttribute().Match(key) is { Success: true } match)
                {
                    // media_attributes[0][id] pairs by index; media_attributes[][id] by order.
                    var isId = match.Groups[2].Value == "id";
                    if (int.TryParse(match.Groups[1].Value, out var index))
                    {
                        var entry = byIndex.GetValueOrDefault(index);
                        byIndex[index] = isId ? (value.ToString(), entry.Description) : (entry.Id, value.ToString());
                    }
                    else
                    {
                        for (var i = 0; i < value.Count; i++)
                        {
                            if (unnumbered.Count <= i)
                            {
                                unnumbered.Add((null, null));
                            }

                            unnumbered[i] = isId ? (value[i], unnumbered[i].Description) : (unnumbered[i].Id, value[i]);
                        }
                    }

                    continue;
                }

                values[key.EndsWith("[]", StringComparison.Ordinal) ? key[..^2] : key] = string.Join(' ', value.Where(v => !string.IsNullOrEmpty(v)));
            }

            attributes.AddRange(byIndex.Values.Concat(unnumbered).Where(x => x.Id is not null).Select(x => (x.Id!, x.Description)));
            return new MastodonParameters(values, attributes, form.Files);
        }

        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.Name == "media_attributes" && property.Value.ValueKind == JsonValueKind.Array)
                    {
                        attributes.AddRange(property.Value.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty("id", out _))
                            .Select(x => (Text(x.GetProperty("id"))!, x.TryGetProperty("description", out var d) ? Text(d) : null)));
                    }
                    else if (property.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var child in property.Value.EnumerateObject())
                        {
                            values[$"{property.Name}[{child.Name}]"] = Text(child.Value);
                        }
                    }
                    else
                    {
                        values[property.Name] = Text(property.Value);
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return new MastodonParameters(values, attributes, null);
    }

    /// <summary>A true or false parameter: true, 1, on or yes count as true. Null when it's missing.</summary>
    public bool? Flag(string name) => Values.GetValueOrDefault(name) is { Length: > 0 } text
        ? text.Trim().ToLowerInvariant() is "true" or "1" or "on" or "yes"
        : null;

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Array => string.Join(' ', value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : x.ToString())),
        JsonValueKind.Null => null,
        _ => value.ToString()
    };

    [GeneratedRegex(@"^media_attributes\[(\d*)\]\[(id|description)\]$")]
    private static partial Regex MediaAttribute();
}
