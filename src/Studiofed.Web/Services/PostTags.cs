using System.Text;
using System.Text.RegularExpressions;

namespace Studiofed.Web.Services;

public static partial class PostTags
{
    public const int MaxTags = 10;
    public const int MaxTagLength = 30;

    /// <summary>
    /// Normalizes user supplied tags: strips leading '#', lowercases, keeps letters, digits and underscores,
    /// drops empties and duplicates, and caps the count and length.
    /// </summary>
    public static List<string> Normalize(IEnumerable<string>? raw)
    {
        var result = new List<string>();
        if (raw is null)
        {
            return result;
        }

        foreach (var value in raw)
        {
            foreach (var part in (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var tag = Clean(part);
                if (tag.Length > 0 && !result.Contains(tag))
                {
                    result.Add(tag);
                    if (result.Count == MaxTags)
                    {
                        return result;
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The hashtags written in a caption, in order, as Mastodon finds them: '#' at the start or after a character
    /// that can't be part of a word or a link, then letters, digits and underscores with at least one non-digit.
    /// </summary>
    public static IEnumerable<string> InText(string? text)
        => string.IsNullOrEmpty(text) ? [] : Hashtag().Matches(text).Select(m => m.Groups["tag"].Value);

    /// <summary>The post's tags: those given, then any written as hashtags in the caption, normalized together.</summary>
    public static List<string> Merge(IEnumerable<string>? given, string? caption)
        => Normalize((given ?? []).Concat(InText(caption)));

    [GeneratedRegex(@"(?<=^|[^\p{L}\p{N}_/#&)])#(?<tag>[\p{L}\p{N}_]*[\p{L}_][\p{L}\p{N}_]*)")]
    internal static partial Regex Hashtag();

    public static string Clean(string value)
    {
        var builder = new StringBuilder();
        foreach (var ch in value.Trim().TrimStart('#').ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                builder.Append(ch);
                if (builder.Length == MaxTagLength)
                {
                    break;
                }
            }
        }

        return builder.ToString();
    }
}
