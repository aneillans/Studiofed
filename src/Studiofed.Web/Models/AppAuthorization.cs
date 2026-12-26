namespace Studiofed.Web.Models;

/// <summary>
/// An app that can act for people here once they approve it (OAuth 2, as on Mastodon). Apps register themselves
/// (POST /api/apps, or POST /api/v1/apps for Mastodon clients), so admins have nothing to set up. The secret is kept only as a hash.
/// </summary>
public sealed class OAuthApp
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecretHash { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Website { get; set; }
    public List<string> RedirectUris { get; set; } = [];

    /// <summary>The most the app may ask for, space-separated (see <see cref="AppScopes"/>).</summary>
    public string Scopes { get; set; } = AppScopes.Read;

    /// <summary>
    /// The app registered at Mastodon's address (POST /api/v1/apps), so it's a Mastodon client: those never renew
    /// their tokens, so its access tokens don't expire, as on Mastodon. Settings → Apps still revokes them.
    /// </summary>
    public bool TokensDoNotExpire { get; set; }

    /// <summary>
    /// Whether the app can keep its secret, so has to send it to get, renew or revoke tokens (RFC 6749 §3.2.1). Apps in
    /// a browser or on a phone can't, and use PKCE. Null when the app didn't say as it registered: then each approval
    /// goes by how its code was swapped (<see cref="AppToken.SecretRequired"/>).
    /// </summary>
    public bool? Confidential { get; set; }

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A one-time authorization code, given to an app after someone approves it, and swapped for tokens.</summary>
public sealed class OAuthCode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string CodeHash { get; set; } = string.Empty;
    public Guid AppId { get; set; }
    public OAuthApp? App { get; set; }
    public Guid LocalUserId { get; set; }
    public string RedirectUri { get; set; } = string.Empty;
    public string Scopes { get; set; } = string.Empty;

    /// <summary>PKCE (S256) challenge, when the app sent one.</summary>
    public string? CodeChallenge { get; set; }

    public DateTimeOffset ExpiresUtc { get; set; }
    public DateTimeOffset? UsedUtc { get; set; }
}

/// <summary>
/// What an app, or a person's own script, can use to act for them. An app's token expires and is renewed with its
/// refresh token, for new ones in a row of their own; a personal token (no app) never expires. Both are kept only as
/// hashes and stop working when revoked, or when the account is suspended or deleted.
/// </summary>
public sealed class AppToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LocalUserId { get; set; }

    /// <summary>The app it was given to; null for a personal token.</summary>
    public Guid? AppId { get; set; }
    public OAuthApp? App { get; set; }

    /// <summary>A personal token's name.</summary>
    public string? Name { get; set; }

    public string Scopes { get; set; } = string.Empty;
    public string AccessTokenHash { get; set; } = string.Empty;
    public DateTimeOffset? AccessExpiresUtc { get; set; }
    public string? RefreshTokenHash { get; set; }
    public DateTimeOffset? RefreshExpiresUtc { get; set; }

    /// <summary>The approval an app's token comes from, shared by every token renewed from it: its code's id.</summary>
    public Guid? GrantId { get; set; }

    /// <summary>When these tokens were given out. <see cref="CreatedUtc"/> is when the person approved the app.</summary>
    public DateTimeOffset? IssuedUtc { get; set; }

    /// <summary>
    /// The token this one renews, until this one is first used. Until then the app may not have received it, so the
    /// earlier one keeps working.
    /// </summary>
    public Guid? ReplacesId { get; set; }

    /// <summary>
    /// The token this one was renewed from. Two renewed from the same one may both be used, as when an app asks twice at
    /// once; if both are then renewed again, one is in someone else's hands.
    /// </summary>
    public Guid? RenewedFromId { get; set; }

    /// <summary>Renewing or revoking this token takes the app's secret: that was what proved whose the code was.</summary>
    public bool SecretRequired { get; set; }

    /// <summary>When a renewed token was first used in place of this one, which ended it.</summary>
    public DateTimeOffset? ReplacedUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedUtc { get; set; }
    public DateTimeOffset? RevokedUtc { get; set; }
}

/// <summary>
/// What an app can be allowed to do. <c>read</c> covers everything signed-in people can look at; <c>write</c> covers
/// every <c>write:…</c> scope. Nothing gives an app the admin and ops API, or account management: password, email,
/// sessions, apps and tokens, invites, moving or deleting the account.
/// </summary>
public static class AppScopes
{
    public const string Read = "read";
    public const string Profile = "profile";
    public const string Write = "write";
    public const string WritePosts = "write:posts";
    public const string WriteAlbums = "write:albums";
    public const string WriteComments = "write:comments";
    public const string WriteLikes = "write:likes";
    public const string WriteBoosts = "write:boosts";
    public const string WriteFollows = "write:follows";
    public const string WriteProfile = "write:profile";
    public const string WriteMedia = "write:media";

    public static readonly IReadOnlyList<(string Scope, string Description)> All =
    [
        (Read, "See everything you can see while signed in, including your account"),
        (Profile, "See your account's name, picture and settings"),
        (Write, "Do everything the write scopes below allow"),
        (WritePosts, "Post photos, and edit and delete your posts"),
        (WriteAlbums, "Create, edit and delete your albums"),
        (WriteComments, "Comment, and delete your comments"),
        (WriteLikes, "Like and unlike posts"),
        (WriteBoosts, "Boost posts to your followers, and undo boosts"),
        (WriteFollows, "Follow and unfollow, and approve or refuse follow requests"),
        (WriteProfile, "Change your profile and posting preferences (not your email or password)"),
        (WriteMedia, "Upload photos to post later (not post them, or change posts)")
    ];

    /// <summary>
    /// Mastodon's scope names and the scopes here that cover them, so Mastodon clients can sign in. Every read:… scope
    /// needs <see cref="Read"/>, as there's only the one. What Studiofed has nothing for (push, lists, filters,
    /// blocks, mutes, bookmarks, reports) is accepted and grants nothing.
    /// </summary>
    private static readonly Dictionary<string, string[]> MastodonScopes = new(StringComparer.Ordinal)
    {
        ["follow"] = [WriteFollows],
        ["push"] = [],
        ["write:statuses"] = [WritePosts, WriteComments, WriteBoosts],
        ["write:favourites"] = [WriteLikes],
        ["write:accounts"] = [WriteProfile],
        ["write:blocks"] = [],
        ["write:bookmarks"] = [],
        ["write:conversations"] = [],
        ["write:filters"] = [],
        ["write:lists"] = [],
        ["write:mutes"] = [],
        ["write:notifications"] = [],
        ["write:reports"] = [],
        ["read:accounts"] = [Read],
        ["read:blocks"] = [Read],
        ["read:bookmarks"] = [Read],
        ["read:favourites"] = [Read],
        ["read:filters"] = [Read],
        ["read:follows"] = [Read],
        ["read:lists"] = [Read],
        ["read:mutes"] = [Read],
        ["read:notifications"] = [Read],
        ["read:search"] = [Read],
        ["read:statuses"] = [Read]
    };

    /// <summary>
    /// Parses space-separated scopes (Mastodon also accepts +), turning Mastodon's names into the scopes here. None
    /// means read. False for an unknown scope.
    /// </summary>
    public static bool TryParse(string? text, out string[] scopes)
    {
        var names = Names(text);
        var known = All.Select(x => x.Scope).ToHashSet(StringComparer.Ordinal);
        if (!names.All(x => known.Contains(x) || MastodonScopes.ContainsKey(x)))
        {
            scopes = [];
            return false;
        }

        // No scope named means read, as on Mastodon. Named scopes that grant nothing here (push alone) stay nothing.
        scopes = names.Length == 0
            ? [Read]
            : names.SelectMany(x => MastodonScopes.TryGetValue(x, out var mapped) ? mapped : [x]).Distinct(StringComparer.Ordinal).ToArray();

        return true;
    }

    private static string[] Names(string? text) =>
        (text ?? string.Empty).Split([' ', '+', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public static string[] Split(string scopes) => scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Whether <paramref name="granted"/> allows <paramref name="required"/>.</summary>
    public static bool Grants(IReadOnlyCollection<string> granted, string required) =>
        granted.Contains(required)
        || (required.StartsWith("write:", StringComparison.Ordinal) && granted.Contains(Write))
        || (required == Profile && granted.Contains(Read));

    /// <summary>Whether everything in <paramref name="requested"/> is allowed by <paramref name="allowed"/>.</summary>
    public static bool Within(IEnumerable<string> requested, IReadOnlyCollection<string> allowed) => requested.All(x => Grants(allowed, x));
}
