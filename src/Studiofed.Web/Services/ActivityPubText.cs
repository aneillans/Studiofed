using System.Net;
using System.Text.RegularExpressions;

namespace Studiofed.Web.Services;

/// <summary>
/// Turns the plain text people type (captions, bios) into the HTML that ActivityPub's content and summary
/// fields carry: escaped, blank lines become paragraphs and single line breaks become &lt;br&gt;.
/// </summary>
public static partial class ActivityPubText
{
    /// <param name="tagHref">When given, hashtags become links to it, marked up as Mastodon marks its own.</param>
    public static string ToHtml(string? text, Func<string, string>? tagHref = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var paragraphs = BlankLines().Split(text.Replace("\r\n", "\n").Trim());
        return string.Concat(paragraphs.Select(p =>
            $"<p>{string.Join("<br>", p.Split('\n').Select(line => Line(line.TrimEnd(), tagHref)))}</p>"));
    }

    private static string Line(string line, Func<string, string>? tagHref)
    {
        if (tagHref is null)
        {
            return WebUtility.HtmlEncode(line);
        }

        var html = new System.Text.StringBuilder();
        var at = 0;
        foreach (Match match in PostTags.Hashtag().Matches(line))
        {
            var tag = match.Groups["tag"].Value;
            html.Append(WebUtility.HtmlEncode(line[at..match.Index])).Append(HashtagLink(tag, tagHref(PostTags.Clean(tag))));
            at = match.Index + match.Length;
        }

        return html.Append(WebUtility.HtmlEncode(line[at..])).ToString();
    }

    /// <summary>A hashtag as Mastodon marks up its own: a link to the tag, shown as #tag.</summary>
    public static string HashtagLink(string tag, string href)
        => $"<a href=\"{WebUtility.HtmlEncode(href)}\" class=\"mention hashtag\" rel=\"tag\">#<span>{WebUtility.HtmlEncode(tag)}</span></a>";

    /// <summary>
    /// The caption as HTML, then, in a paragraph of their own, the post's tags it doesn't already mention. Tags given
    /// beside the caption (PostyFox sends them so) otherwise exist only in the Note's tag list, which Mastodon shows
    /// under the post but Iceshrimp and other Misskey forks neither show nor search.
    /// </summary>
    public static string PostHtml(string? caption, IEnumerable<string> tags, Func<string, string> tagHref)
    {
        var html = ToHtml(caption, tagHref);
        var written = PostTags.InText(caption).Select(PostTags.Clean).ToHashSet();
        var missing = tags.Where(t => !written.Contains(PostTags.Clean(t))).ToList();
        return missing.Count == 0
            ? html
            : $"{html}<p>{string.Join(' ', missing.Select(t => HashtagLink(t, tagHref(PostTags.Clean(t)))))}</p>";
    }

    /// <summary>
    /// Remote content and bios arrive as HTML. We keep them as plain text (React escapes it on display):
    /// paragraphs become blank lines, &lt;br&gt; a line break, tags go and entities are decoded.
    /// </summary>
    public static string FromHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var text = LineBreak().Replace(html, "\n");
        text = ParagraphEnd().Replace(text, "\n\n");
        text = Tag().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = ManyBlankLines().Replace(text.Replace("\r\n", "\n"), "\n\n");
        return text.Trim();
    }

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"</p\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphEnd();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyBlankLines();
}
