using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// How a person is shown beside a like or a comment. Local people open their page here (<c>/@name</c>); remote
/// people open theirs on their own server. Emojis are the custom emoji in the name.
/// </summary>
public sealed record AccountSummary(bool IsRemote, string Handle, string Username, string DisplayName, string? AvatarUrl, string? ProfileUrl, IReadOnlyList<EmojiView>? Emojis = null)
{
    public static AccountSummary Local(LocalUser user, string localDomain) => new(
        false,
        $"@{user.Username}@{localDomain}",
        user.Username,
        string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName,
        MediaUrls.ResolveAvatarUrl(user.Username, user.IconUrl),
        $"/@{user.Username}",
        user.Emojis.Count == 0 ? null : EmojiView.From(user.Emojis));

    public static AccountSummary Remote(RemoteActor actor) => new(
        true,
        actor.Handle,
        actor.Username,
        string.IsNullOrWhiteSpace(actor.DisplayName) ? actor.Username : actor.DisplayName,
        actor.AvatarUrl,
        actor.ProfileUrl ?? actor.Uri,
        actor.Emojis.Count == 0 ? null : EmojiView.From(actor.Emojis));

    /// <summary>An actor never stored here: named from their URI, which is also their link.</summary>
    public static AccountSummary FromUri(string actorUri)
    {
        var uri = Uri.TryCreate(actorUri, UriKind.Absolute, out var parsed) ? parsed : null;
        var name = uri?.Segments.LastOrDefault()?.Trim('/') is { Length: > 0 } last ? last : actorUri;
        return new(true, $"@{name}@{uri?.Authority}", name, name, null, actorUri);
    }

    /// <summary>The remote actor if stored, otherwise one named from <paramref name="actorUri"/>.</summary>
    public static AccountSummary RemoteOrUri(string actorUri, IReadOnlyDictionary<string, RemoteActor> stored)
        => stored.TryGetValue(actorUri, out var actor) ? Remote(actor) : FromUri(actorUri);
}
