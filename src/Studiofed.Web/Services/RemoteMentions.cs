using System.Text.Json;
using System.Text.RegularExpressions;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// The people a Note or an actor's bio from another server mentions, kept so the handles in its text can be linked
/// once it's stored as plain text. Mastodon shows every mention as a bare @name, whoever's server it's on; only its
/// Mention tag (for a Note) or the mention link's address (in a bio, whose actor has no Mention tags) says who that is.
/// </summary>
public static partial class RemoteMentions
{
    public const int Max = 50;

    /// <summary>
    /// The mentions in <paramref name="obj"/>'s tag list and, for those it lacks, the mention links in
    /// <paramref name="html"/>. Each is <see cref="PostMention.Written"/> as <paramref name="text"/> (the HTML as
    /// plain text) shows it: the full handle when the text has it, otherwise the bare name, when no other mention
    /// shares it. A bare name with no server is on the author's server when its address is (its handle then takes
    /// <paramref name="authorDomain"/>, which may differ from the server's host name); otherwise on its address's host.
    /// </summary>
    public static List<PostMention> Of(JsonElement obj, string authorUri, string authorDomain, string? html, string text)
    {
        var authorHost = Uri.TryCreate(authorUri, UriKind.Absolute, out var author) ? author.Host : null;
        var found = new List<(string Handle, Uri Href)>();
        foreach (var (name, href) in Tags(obj).Concat(Links(html)))
        {
            var bare = name?.Trim().TrimStart('@').ToLowerInvariant();
            if (string.IsNullOrEmpty(bare) || bare.Contains(' ') || bare.Count(c => c == '@') > 1
                || !Uri.TryCreate(href, UriKind.Absolute, out var address) || address.Scheme is not ("https" or "http"))
            {
                continue;
            }

            var server = bare.Contains('@') ? null
                : string.Equals(address.Host, authorHost, StringComparison.OrdinalIgnoreCase) ? authorDomain
                : address.Host;
            var handle = server is null ? bare : $"{bare}@{server.ToLowerInvariant()}";
            if (found.All(x => x.Handle != handle))
            {
                found.Add((handle, address));
            }

            if (found.Count == Max)
            {
                break;
            }
        }

        var written = Mentions.Pattern().Matches(text).Select(Mentions.Written).ToHashSet(StringComparer.Ordinal);
        return found.Select(x =>
        {
            var name = x.Handle.Split('@')[0];
            var shownBare = !written.Contains(x.Handle) && written.Contains(name) && found.Count(y => y.Handle.Split('@')[0] == name) == 1;
            return new PostMention(shownBare ? name : x.Handle, $"@{x.Handle}", x.Href.AbsoluteUri, x.Href.AbsoluteUri, null);
        }).ToList();
    }

    /// <summary>What the website needs to link a handle in the text: as written, and the full handle.</summary>
    public static IEnumerable<object> View(IEnumerable<PostMention> mentions)
        => mentions.Where(x => !x.Former).Select(x => new { written = x.Written, handle = x.Handle });

    private static IEnumerable<(string? Name, string? Href)> Tags(JsonElement obj)
    {
        if (!obj.TryGetProperty("tag", out var tag))
        {
            return [];
        }

        var items = tag.ValueKind == JsonValueKind.Array ? tag.EnumerateArray().ToList() : [tag];
        return items
            .Where(x => x.ValueKind == JsonValueKind.Object && InboundChecks.Text(x, "type") == "Mention")
            .Select(x => (InboundChecks.Text(x, "name"), InboundChecks.Text(x, "href")));
    }

    // Links classed as mentions (Mastodon's u-url mention), not hashtags: their text is the handle, their address the
    // profile page.
    private static IEnumerable<(string? Name, string? Href)> Links(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            yield break;
        }

        foreach (Match link in Link().Matches(html))
        {
            var attributes = link.Groups["attributes"].Value;
            var classes = Attribute(attributes, "class")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            if (classes.Contains("mention") && !classes.Contains("hashtag"))
            {
                yield return (ActivityPubText.FromHtml(link.Groups["text"].Value), Attribute(attributes, "href"));
            }
        }
    }

    private static string? Attribute(string attributes, string name)
        => Regex.Match(attributes, $@"(?:^|\s){name}\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')", RegexOptions.IgnoreCase) is { Success: true } m
            ? System.Net.WebUtility.HtmlDecode(m.Groups["v"].Value)
            : null;

    [GeneratedRegex(@"<a\b(?<attributes>[^>]*)>(?<text>.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Link();
}
