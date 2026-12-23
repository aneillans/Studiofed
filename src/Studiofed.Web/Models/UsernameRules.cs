using System.Text.RegularExpressions;

namespace Studiofed.Web.Models;

/// <summary>
/// Rules for new usernames. Like Mastodon, local usernames are letters, digits and underscores, so they
/// work unescaped in acct: handles and in /@username and /username profile links. Usernames are unique
/// regardless of case. Reserved names can't be registered or created by an admin; the seeded admin
/// account (Federation:DefaultAdminUsername) is created directly and isn't affected.
/// </summary>
public static partial class UsernameRules
{
    public const int MinLength = 3;
    public const int MaxLength = 30;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        // The app's pages and the server's own paths, so /username never clashes with one.
        "about", "actor", "admin", "api", "assets", "auth", "emojis", "explore", "feed", "healthz", "help", "inbox",
        "login", "logout", "nodeinfo", "notifications", "outbox", "photo", "posts", "privacy", "profile",
        "register", "rules", "search", "settings", "signin", "signup", "site", "tags", "terms", "upload", "users",

        // Staff and system roles someone could pose as (Mastodon reserves the first eight).
        "support", "root", "webmaster", "administrator", "mod", "moderator", "mods", "moderators",
        "official", "owner", "security", "staff", "studiofed", "system",

        // Role mailboxes (RFC 2142) and no-reply senders.
        "abuse", "hostmaster", "info", "noreply", "no_reply", "postmaster",

        // ActivityPub: the relay actor's own username, and words that read as audiences or collections.
        "everyone", "followers", "following", "instance", "public", "relay",

        // Placeholders that show up in code and logs.
        "anonymous", "deleted", "null", "undefined"
    };

    /// <summary>The reserved names, for documentation and tests.</summary>
    public static IReadOnlyCollection<string> ReservedNames => Reserved;

    /// <summary>Returns why <paramref name="username"/> can't be registered, or null when it can.</summary>
    public static string? Validate(string username)
    {
        if (username.Length < MinLength || username.Length > MaxLength)
        {
            return $"Username must be between {MinLength} and {MaxLength} characters.";
        }

        if (!Allowed().IsMatch(username))
        {
            return "Username can only contain letters, numbers and underscores.";
        }

        return Reserved.Contains(username) ? "That username is reserved." : null;
    }

    [GeneratedRegex("^[A-Za-z0-9_]+$")]
    private static partial Regex Allowed();
}
