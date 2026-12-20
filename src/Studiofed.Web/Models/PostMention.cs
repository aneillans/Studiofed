namespace Studiofed.Web.Models;

/// <summary>Someone a post's caption, a comment or a bio mentions, looked up when it was published or last edited.</summary>
/// <param name="Written">The handle as the text has it, without the first @ and in lower case: name@server, or name for someone here.</param>
/// <param name="Handle">The full handle, @name@server, which names the Note's Mention.</param>
/// <param name="Uri">The actor's id.</param>
/// <param name="Url">Their profile page, which the link in the text opens.</param>
/// <param name="Inbox">A remote account's inbox; null for someone here.</param>
/// <param name="Former">
/// No longer in the caption. Their server still holds the post, so it's still sent edits and the deletion.
/// </param>
public sealed record PostMention(string Written, string Handle, string Uri, string Url, string? Inbox, bool Former = false);
