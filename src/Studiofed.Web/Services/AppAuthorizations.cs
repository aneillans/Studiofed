using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>An OAuth 2 error (RFC 6749 §5.2): <paramref name="Error"/> is the code, such as invalid_grant.</summary>
public sealed record OAuthError(string Error, string Description);

/// <summary>Tokens given to an app. <paramref name="ExpiresIn"/> is in seconds; null for a token that doesn't expire.</summary>
public sealed record TokenGrant(string AccessToken, string? RefreshToken, string Scopes, DateTimeOffset CreatedUtc, int? ExpiresIn);

/// <summary>A checked authorization request: the app, where to send the code, and the scopes asked for.</summary>
public sealed record AuthorizationRequest(OAuthApp App, string RedirectUri, string[] Scopes, string? CodeChallenge);

/// <summary>
/// Apps acting for people here, as on Mastodon: apps register themselves, people approve them (authorization code,
/// with PKCE when the app sends a challenge), and apps get an access token that expires and a refresh token that
/// changes each time it's used. People can also make personal tokens for their own scripts, which don't expire.
/// Every token and secret is stored only as a hash.
/// </summary>
public sealed class AppAuthorizations(AppDbContext db, IOptions<AppsOptions> options)
{
    /// <summary>Access tokens (from apps and personal ones) start with this, so they're told from session tokens at once.</summary>
    public const string AccessPrefix = "sfa_";
    public const string RefreshPrefix = "sfr_";

    /// <summary>The redirect URI for apps that can't receive one: the code is shown to copy instead.</summary>
    public const string OutOfBand = "urn:ietf:wg:oauth:2.0:oob";

    public const int MaxRedirectUris = 5;
    public const int MaxNameLength = 100;
    public const int MaxUriLength = 2000;

    private static readonly HashSet<string> UnsafeSchemes = new(StringComparer.OrdinalIgnoreCase) { "javascript", "data", "file", "vbscript", "about", "blob" };

    private AppsOptions Options => options.Value;

    /// <summary>Whether an Authorization header carries an app's or personal access token.</summary>
    public static bool IsAppToken(string? authorizationHeader) =>
        authorizationHeader is not null
        && authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        && authorizationHeader["Bearer ".Length..].Trim().StartsWith(AccessPrefix, StringComparison.Ordinal);

    /// <summary>The live token behind an access token (with or without "Bearer "), or null.</summary>
    public async Task<AppToken?> FindActiveAsync(string? token, CancellationToken cancellationToken = default)
    {
        var raw = token?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true ? token["Bearer ".Length..].Trim() : token?.Trim();
        if (string.IsNullOrEmpty(raw) || !raw.StartsWith(AccessPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var hash = Passwords.HashToken(raw);
        var now = DateTimeOffset.UtcNow;
        return await db.AppTokens.AsNoTracking()
            .FirstOrDefaultAsync(x => x.AccessTokenHash == hash && x.RevokedUtc == null && (x.AccessExpiresUtc == null || x.AccessExpiresUtc > now), cancellationToken);
    }

    /// <summary>Records that a token was used, at most once an hour, for the list of authorised apps.</summary>
    public async Task TouchAsync(AppToken token, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        if (token.LastUsedUtc is { } last && now - last < TimeSpan.FromHours(1))
        {
            return;
        }

        if (await db.AppTokens.FirstOrDefaultAsync(x => x.Id == token.Id, cancellationToken) is { } stored)
        {
            stored.LastUsedUtc = now;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    // ---- registering an app ----

    /// <summary>
    /// Registers an app. Returns it with its secret (shown only now), or the error. A Mastodon client (one registered
    /// at Mastodon's address) gets access tokens that don't expire.
    /// </summary>
    public async Task<(OAuthApp? App, string? Secret, OAuthError? Error)> RegisterAsync(
        string? name, IReadOnlyList<string> redirectUris, string? scopes, string? website, bool mastodonClient = false, CancellationToken cancellationToken = default)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
        {
            return (null, null, new OAuthError("invalid_client_metadata", $"client_name is required, up to {MaxNameLength} characters."));
        }

        var uris = redirectUris.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (uris.Count == 0 || uris.Count > MaxRedirectUris || !uris.All(IsAllowedRedirectUri))
        {
            return (null, null, new OAuthError("invalid_redirect_uri",
                $"Give 1 to {MaxRedirectUris} redirect URIs: absolute, without a fragment, https (http only for localhost) or an app's own scheme, or {OutOfBand}."));
        }

        if (!AppScopes.TryParse(scopes, out var parsed))
        {
            return (null, null, new OAuthError("invalid_scope", "Unknown scope. Known scopes: " + string.Join(' ', AppScopes.All.Select(x => x.Scope))));
        }

        website = string.IsNullOrWhiteSpace(website) ? null : website.Trim();
        if (website is not null && (website.Length > MaxUriLength || !Uri.TryCreate(website, UriKind.Absolute, out var site) || (site.Scheme != Uri.UriSchemeHttps && site.Scheme != Uri.UriSchemeHttp)))
        {
            return (null, null, new OAuthError("invalid_client_metadata", "website must be an http or https address."));
        }

        var secret = Passwords.NewToken();
        var app = new OAuthApp
        {
            ClientId = Passwords.NewToken(),
            ClientSecretHash = Passwords.HashToken(secret),
            Name = name,
            Website = website,
            RedirectUris = uris,
            Scopes = string.Join(' ', parsed),
            TokensDoNotExpire = mastodonClient
        };
        db.OAuthApps.Add(app);
        await db.SaveChangesAsync(cancellationToken);
        return (app, secret, null);
    }

    public static bool IsAllowedRedirectUri(string uri)
    {
        if (uri == OutOfBand)
        {
            return true;
        }

        if (uri.Length > MaxUriLength || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !string.IsNullOrEmpty(parsed.Fragment) || UnsafeSchemes.Contains(parsed.Scheme))
        {
            return false;
        }

        // A web redirect must be https, except to this machine (apps listening on localhost while someone signs in).
        return parsed.Scheme != Uri.UriSchemeHttp || parsed.IsLoopback;
    }

    // ---- authorizing ----

    /// <summary>
    /// Checks an authorization request (RFC 6749 §4.1.1, with PKCE, RFC 7636). The redirect URI may be left out when
    /// the app has only one. Scopes default to read, and must be within those the app registered.
    /// </summary>
    public async Task<(AuthorizationRequest? Request, OAuthError? Error)> CheckAsync(
        string? clientId, string? redirectUri, string? scope, string? responseType, string? codeChallenge, string? codeChallengeMethod,
        CancellationToken cancellationToken = default)
    {
        var app = string.IsNullOrEmpty(clientId) ? null : await db.OAuthApps.AsNoTracking().FirstOrDefaultAsync(x => x.ClientId == clientId, cancellationToken);
        if (app is null)
        {
            return (null, new OAuthError("invalid_client", "No app with that client_id is registered here."));
        }

        var redirect = string.IsNullOrEmpty(redirectUri) && app.RedirectUris.Count == 1 ? app.RedirectUris[0] : redirectUri;
        if (redirect is null || !app.RedirectUris.Contains(redirect, StringComparer.Ordinal))
        {
            return (null, new OAuthError("invalid_redirect_uri", "redirect_uri isn't one the app registered."));
        }

        if (responseType != "code")
        {
            return (null, new OAuthError("unsupported_response_type", "Only response_type=code is supported."));
        }

        if (!AppScopes.TryParse(scope, out var scopes) || !AppScopes.Within(scopes, AppScopes.Split(app.Scopes)))
        {
            return (null, new OAuthError("invalid_scope", $"Ask for scopes within those the app registered: {app.Scopes}."));
        }

        if (!string.IsNullOrEmpty(codeChallenge) && (codeChallengeMethod != "S256" || codeChallenge.Length != 43))
        {
            return (null, new OAuthError("invalid_request", "Only PKCE with code_challenge_method=S256 is supported."));
        }

        return (new AuthorizationRequest(app, redirect, scopes, string.IsNullOrEmpty(codeChallenge) ? null : codeChallenge), null);
    }

    /// <summary>Someone approved the app: a one-time code for it.</summary>
    public async Task<string> IssueCodeAsync(AuthorizationRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        var code = Passwords.NewToken();
        db.OAuthCodes.Add(new OAuthCode
        {
            CodeHash = Passwords.HashToken(code),
            AppId = request.App.Id,
            LocalUserId = userId,
            RedirectUri = request.RedirectUri,
            Scopes = string.Join(' ', request.Scopes),
            CodeChallenge = request.CodeChallenge,
            ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, Options.AuthorizationCodeMinutes))
        });
        await db.SaveChangesAsync(cancellationToken);
        return code;
    }

    // ---- tokens ----

    /// <summary>
    /// Swaps a code for tokens (RFC 6749 §4.1.3). A code with a PKCE challenge needs its verifier; one without needs
    /// the app's secret. Each code works once.
    /// </summary>
    public async Task<(TokenGrant? Grant, OAuthError? Error)> ExchangeCodeAsync(
        string? clientId, string? clientSecret, string? code, string? redirectUri, string? codeVerifier, CancellationToken cancellationToken = default)
    {
        var app = await AppAsync(clientId, cancellationToken);
        if (app is null)
        {
            return (null, new OAuthError("invalid_client", "Unknown client_id."));
        }

        if (clientSecret is not null && !SecretMatches(app, clientSecret))
        {
            return (null, new OAuthError("invalid_client", "Wrong client_secret."));
        }

        var hash = string.IsNullOrEmpty(code) ? null : Passwords.HashToken(code);
        var stored = hash is null ? null : await db.OAuthCodes.FirstOrDefaultAsync(x => x.CodeHash == hash, cancellationToken);
        if (stored is null || stored.AppId != app.Id || stored.UsedUtc is not null || stored.ExpiresUtc <= DateTimeOffset.UtcNow)
        {
            return (null, new OAuthError("invalid_grant", "The code is unknown, used, expired or for another app."));
        }

        if (stored.RedirectUri != (string.IsNullOrEmpty(redirectUri) && app.RedirectUris.Count == 1 ? app.RedirectUris[0] : redirectUri))
        {
            return (null, new OAuthError("invalid_grant", "redirect_uri doesn't match the authorization request."));
        }

        if (stored.CodeChallenge is not null ? !VerifierMatches(stored.CodeChallenge, codeVerifier) : clientSecret is null)
        {
            return (null, new OAuthError("invalid_grant", stored.CodeChallenge is not null ? "Wrong or missing code_verifier." : "client_secret is required without PKCE."));
        }

        TokenGrant? grant = null;
        var user = await db.LocalUsers.IgnoreQueryFilters().FirstAsync(x => x.Id == stored.LocalUserId, cancellationToken);
        var refused = await AccountLock.RunAsync(db, user, async () =>
        {
            // It may have been used meanwhile, or ended with the account's other access.
            await db.Entry(stored).ReloadAsync(cancellationToken);
            if (stored.UsedUtc is not null || !user.IsActive)
            {
                return "The code is unknown, used, expired or for another app.";
            }

            stored.UsedUtc = DateTimeOffset.UtcNow;
            var token = new AppToken { LocalUserId = stored.LocalUserId, AppId = app.Id, Scopes = stored.Scopes };
            grant = Renew(token, app);
            db.AppTokens.Add(token);
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return refused is null ? (grant, null) : (null, new OAuthError("invalid_grant", refused));
    }

    /// <summary>
    /// Ends every app's and personal token of an account when it's next saved, and codes not yet swapped for one, as
    /// Mastodon's revoke_access! does.
    /// </summary>
    public static async Task EndAccessAsync(AppDbContext db, Guid userId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var token in await db.AppTokens.Where(x => x.LocalUserId == userId && x.RevokedUtc == null).ToListAsync(cancellationToken))
        {
            token.RevokedUtc = now;
        }

        foreach (var code in await db.OAuthCodes.Where(x => x.LocalUserId == userId && x.UsedUtc == null).ToListAsync(cancellationToken))
        {
            code.UsedUtc = now;
        }
    }

    /// <summary>
    /// Renews an app's tokens with its refresh token (RFC 6749 §6). Both change; the old ones stop working. Fewer
    /// scopes may be asked for, never more.
    /// </summary>
    public async Task<(TokenGrant? Grant, OAuthError? Error)> RefreshAsync(
        string? clientId, string? clientSecret, string? refreshToken, string? scope, CancellationToken cancellationToken = default)
    {
        var app = await AppAsync(clientId, cancellationToken);
        if (app is null || (clientSecret is not null && !SecretMatches(app, clientSecret)))
        {
            return (null, new OAuthError("invalid_client", "Unknown client_id or wrong client_secret."));
        }

        var hash = string.IsNullOrEmpty(refreshToken) ? null : Passwords.HashToken(refreshToken);
        var now = DateTimeOffset.UtcNow;
        var token = hash is null ? null : await db.AppTokens.FirstOrDefaultAsync(x => x.RefreshTokenHash == hash, cancellationToken);
        if (token is null || token.AppId != app.Id || token.RevokedUtc is not null || token.RefreshExpiresUtc <= now)
        {
            return (null, new OAuthError("invalid_grant", "The refresh token is unknown, revoked, expired or for another app."));
        }

        if (!string.IsNullOrWhiteSpace(scope))
        {
            if (!AppScopes.TryParse(scope, out var narrower) || !AppScopes.Within(narrower, AppScopes.Split(token.Scopes)))
            {
                return (null, new OAuthError("invalid_scope", $"Ask for scopes within those granted: {token.Scopes}."));
            }

            token.Scopes = string.Join(' ', narrower);
        }

        var grant = Renew(token, app);
        await db.SaveChangesAsync(cancellationToken);
        return (grant, null);
    }

    /// <summary>Revokes an app's access or refresh token (RFC 7009). Unknown tokens are ignored, as the RFC asks.</summary>
    public async Task<OAuthError?> RevokeAsync(string? clientId, string? clientSecret, string? token, CancellationToken cancellationToken = default)
    {
        var app = await AppAsync(clientId, cancellationToken);
        if (app is null || (clientSecret is not null && !SecretMatches(app, clientSecret)))
        {
            return new OAuthError("invalid_client", "Unknown client_id or wrong client_secret.");
        }

        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        var hash = Passwords.HashToken(token);
        var stored = await db.AppTokens.FirstOrDefaultAsync(x => x.AccessTokenHash == hash || x.RefreshTokenHash == hash, cancellationToken);
        if (stored is { RevokedUtc: null } && stored.AppId == app.Id)
        {
            stored.RevokedUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }

        return null;
    }

    // ---- the account's own apps and tokens ----

    /// <summary>A personal token for someone's own scripts: no app, no expiry. The token is shown only now.</summary>
    public async Task<(AppToken Token, string Raw)> CreatePersonalAsync(Guid userId, string name, string[] scopes, CancellationToken cancellationToken = default)
    {
        var raw = AccessPrefix + Passwords.NewToken();
        var token = new AppToken
        {
            LocalUserId = userId,
            Name = name,
            Scopes = string.Join(' ', scopes),
            AccessTokenHash = Passwords.HashToken(raw)
        };
        db.AppTokens.Add(token);
        await db.SaveChangesAsync(cancellationToken);
        return (token, raw);
    }

    /// <summary>The apps someone has authorised that can still act for them, with their tokens' combined scopes.</summary>
    public async Task<IReadOnlyList<AuthorisedApp>> ListAuthorisedAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var tokens = await db.AppTokens.AsNoTracking().Include(x => x.App)
            .Where(x => x.LocalUserId == userId && x.AppId != null && x.RevokedUtc == null && (x.RefreshExpiresUtc > now || x.AccessExpiresUtc == null || x.AccessExpiresUtc > now))
            .ToListAsync(cancellationToken);
        return [.. tokens.GroupBy(x => x.AppId!.Value)
            .Select(g => new AuthorisedApp(
                g.Key,
                g.First().App!.Name,
                g.First().App!.Website,
                [.. g.SelectMany(x => AppScopes.Split(x.Scopes)).Distinct().Order(StringComparer.Ordinal)],
                g.Min(x => x.CreatedUtc),
                g.Max(x => x.LastUsedUtc)))
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Stops an app acting for someone: all its tokens for them. False if it had none.</summary>
    public Task<bool> RevokeAppAsync(Guid userId, Guid appId, CancellationToken cancellationToken = default)
        => RevokeWhereAsync(x => x.LocalUserId == userId && x.AppId == appId, cancellationToken);

    /// <summary>Revokes one of someone's personal tokens. False if there was no such token.</summary>
    public Task<bool> RevokePersonalAsync(Guid userId, Guid tokenId, CancellationToken cancellationToken = default)
        => RevokeWhereAsync(x => x.LocalUserId == userId && x.Id == tokenId && x.AppId == null, cancellationToken);

    /// <summary>Someone's personal tokens that still work.</summary>
    public async Task<IReadOnlyList<AppToken>> ListPersonalAsync(Guid userId, CancellationToken cancellationToken = default)
        => await db.AppTokens.AsNoTracking()
            .Where(x => x.LocalUserId == userId && x.AppId == null && x.RevokedUtc == null)
            .OrderByDescending(x => x.CreatedUtc)
            .ToListAsync(cancellationToken);

    /// <summary>Ends every app's and personal token of an account, as when its password is reset.</summary>
    public Task RevokeAllAsync(Guid userId, CancellationToken cancellationToken = default)
        => RevokeWhereAsync(x => x.LocalUserId == userId, cancellationToken);

    private async Task<bool> RevokeWhereAsync(System.Linq.Expressions.Expression<Func<AppToken, bool>> which, CancellationToken cancellationToken)
    {
        var tokens = await db.AppTokens.Where(which).Where(x => x.RevokedUtc == null).ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        tokens.ForEach(x => x.RevokedUtc = now);
        await db.SaveChangesAsync(cancellationToken);
        return tokens.Count > 0;
    }

    // ---- helpers ----

    private Task<OAuthApp?> AppAsync(string? clientId, CancellationToken cancellationToken) =>
        string.IsNullOrEmpty(clientId) ? Task.FromResult<OAuthApp?>(null) : db.OAuthApps.FirstOrDefaultAsync(x => x.ClientId == clientId, cancellationToken);

    private static bool SecretMatches(OAuthApp app, string secret) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Passwords.HashToken(secret)), Encoding.ASCII.GetBytes(app.ClientSecretHash));

    // RFC 7636 §4.6: BASE64URL(SHA256(verifier)) equals the challenge. Verifiers are 43 to 128 characters.
    private static bool VerifierMatches(string challenge, string? verifier)
    {
        if (verifier is null || verifier.Length is < 43 or > 128)
        {
            return false;
        }

        var computed = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    // New access and refresh tokens for an app's token row. A Mastodon client's access token doesn't expire.
    private TokenGrant Renew(AppToken token, OAuthApp app)
    {
        var now = DateTimeOffset.UtcNow;
        var access = AccessPrefix + Passwords.NewToken();
        var refresh = RefreshPrefix + Passwords.NewToken();
        var lifetime = app.TokensDoNotExpire ? (TimeSpan?)null : TimeSpan.FromMinutes(Math.Max(1, Options.AccessTokenMinutes));
        token.AccessTokenHash = Passwords.HashToken(access);
        token.AccessExpiresUtc = now + lifetime;
        token.RefreshTokenHash = Passwords.HashToken(refresh);
        token.RefreshExpiresUtc = now.AddDays(Math.Max(1, Options.RefreshTokenDays));
        return new TokenGrant(access, refresh, token.Scopes, now, lifetime is { } l ? (int)l.TotalSeconds : null);
    }
}

/// <summary>An app someone has authorised, for Settings.</summary>
public sealed record AuthorisedApp(Guid Id, string Name, string? Website, string[] Scopes, DateTimeOffset AuthorisedUtc, DateTimeOffset? LastUsedUtc);
