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
            html.Append(WebUtility.HtmlEncode(line[at..match.Index]))
                .Append($"<a href=\"{WebUtility.HtmlEncode(tagHref(PostTags.Clean(tag)))}\" class=\"mention hashtag\" rel=\"tag\">#<span>{WebUtility.HtmlEncode(tag)}</span></a>");
            at = match.Index + match.Length;
        }

        return html.Append(WebUtility.HtmlEncode(line[at..])).ToString();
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
