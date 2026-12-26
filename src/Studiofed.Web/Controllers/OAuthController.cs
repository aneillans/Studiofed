using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>
/// Apps acting for people here, shaped like Mastodon's OAuth so its client libraries and habits carry over: apps
/// register (POST /api/apps, or Mastodon's POST /api/v1/apps), send people to /oauth/authorize (the app's consent
/// page), and swap the code at POST /oauth/token. Settings lists authorised apps and personal tokens. See docs/APPS.md.
/// </summary>
[ApiController]
public sealed class OAuthController(AppAuthorizations apps, IAuthService authService, PublicUrls urls) : ControllerBase
{
    public const string RateLimitPolicy = "apps";

    // ---- registering an app ----

    /// <summary>
    /// Registers a Mastodon client, at Mastodon's address. Its access tokens don't expire, as on Mastodon, since
    /// Mastodon clients never renew them. Studiofed's own apps register at <see cref="RegisterApp"/> instead.
    /// </summary>
    [HttpPost("/api/v1/apps")]
    [EnableRateLimiting(RateLimitPolicy)]
    public Task<IActionResult> Register(CancellationToken cancellationToken) => RegisterAsync(mastodonClient: true, cancellationToken);

    /// <summary>Registers an app. Its access tokens expire and are renewed with the refresh token.</summary>
    [HttpPost("/api/apps")]
    [EnableRateLimiting(RateLimitPolicy)]
    public Task<IActionResult> RegisterApp(CancellationToken cancellationToken) => RegisterAsync(mastodonClient: false, cancellationToken);

    private async Task<IActionResult> RegisterAsync(bool mastodonClient, CancellationToken cancellationToken)
    {
        var (values, redirectUris) = await ReadParametersAsync(cancellationToken);
        var (app, secret, error) = await apps.RegisterAsync(
            values.GetValueOrDefault("client_name"), redirectUris, values.GetValueOrDefault("scopes"), values.GetValueOrDefault("website"), mastodonClient,
            values.GetValueOrDefault("token_endpoint_auth_method"), cancellationToken);
        if (error is not null)
        {
            return OAuthErrorResult(error);
        }

        return Ok(new
        {
            id = app!.Id.ToString(),
            name = app.Name,
            website = app.Website,
            scopes = AppScopes.Split(app.Scopes),
            redirect_uri = string.Join('\n', app.RedirectUris),
            redirect_uris = app.RedirectUris,
            client_id = app.ClientId,
            client_secret = secret,
            client_secret_expires_at = 0,
            token_endpoint_auth_method = app.Confidential switch { true => "client_secret_post", false => "none", _ => null }
        });
    }

    // ---- discovery (RFC 8414) ----

    [HttpGet("/.well-known/oauth-authorization-server")]
    public IActionResult Metadata()
    {
        var issuer = urls.Absolute(Request, "/").TrimEnd('/');
        return Ok(new
        {
            issuer,
            authorization_endpoint = $"{issuer}/oauth/authorize",
            token_endpoint = $"{issuer}/oauth/token",
            revocation_endpoint = $"{issuer}/oauth/revoke",
            // Studiofed's own registration, whose tokens expire; Mastodon apps know /api/v1/apps without being told.
            app_registration_endpoint = $"{issuer}/api/apps",
            scopes_supported = AppScopes.All.Select(x => x.Scope),
            response_types_supported = new[] { "code" },
            response_modes_supported = new[] { "query" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            code_challenge_methods_supported = new[] { "S256" },
            token_endpoint_auth_methods_supported = new[] { "client_secret_post", "client_secret_basic", "none" }
        });
    }

    // ---- the consent page (the SPA's /oauth/authorize) ----

    /// <summary>What the consent page shows: the app, and what it asks for. 400 with an OAuth error if the request is bad.</summary>
    [HttpGet("/api/oauth/authorize")]
    public async Task<IActionResult> Describe(
        [FromQuery(Name = "client_id")] string? clientId,
        [FromQuery(Name = "redirect_uri")] string? redirectUri,
        [FromQuery(Name = "scope")] string? scope,
        [FromQuery(Name = "response_type")] string? responseType,
        [FromQuery(Name = "code_challenge")] string? codeChallenge,
        [FromQuery(Name = "code_challenge_method")] string? codeChallengeMethod,
        CancellationToken cancellationToken)
    {
        var (request, error) = await apps.CheckAsync(clientId, redirectUri, scope, responseType, codeChallenge, codeChallengeMethod, cancellationToken);
        if (error is not null)
        {
            return OAuthErrorResult(error);
        }

        return Ok(new
        {
            app = new { name = request!.App.Name, website = request.App.Website },
            redirectUri = request.RedirectUri,
            outOfBand = request.RedirectUri == AppAuthorizations.OutOfBand,
            scopes = request.Scopes.Select(s => new { scope = s, description = AppScopes.All.First(x => x.Scope == s).Description })
        });
    }

    /// <summary>
    /// The signed-in person approves or refuses the app. Answers where to send the browser next (the app's redirect
    /// URI with the code, or with error=access_denied), or the code itself for an out-of-band app.
    /// </summary>
    [HttpPost("/api/oauth/authorize")]
    public async Task<IActionResult> Decide([FromBody] AuthorizeDecision body, CancellationToken cancellationToken)
    {
        var user = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        var (request, error) = await apps.CheckAsync(body.ClientId, body.RedirectUri, body.Scope, body.ResponseType, body.CodeChallenge, body.CodeChallengeMethod, cancellationToken);
        if (error is not null)
        {
            return OAuthErrorResult(error);
        }

        var outOfBand = request!.RedirectUri == AppAuthorizations.OutOfBand;
        if (!body.Approve)
        {
            return Ok(new { redirectTo = outOfBand ? null : WithQuery(request.RedirectUri, ("error", "access_denied"), ("state", body.State)) });
        }

        if (await apps.IssueCodeAsync(request, user.Id, Request.Headers.Authorization, cancellationToken) is not { } code)
        {
            return Unauthorized();
        }

        return outOfBand
            ? Ok(new { code })
            : Ok(new { redirectTo = WithQuery(request.RedirectUri, ("code", code), ("state", body.State)) });
    }

    // ---- tokens (RFC 6749, RFC 7009) ----

    [HttpPost("/oauth/token")]
    [EnableRateLimiting(RateLimitPolicy)]
    public async Task<IActionResult> Token(CancellationToken cancellationToken)
    {
        var (values, _) = await ReadParametersAsync(cancellationToken);
        var (clientId, clientSecret) = ClientCredentials(values);
        var (grant, error) = values.GetValueOrDefault("grant_type") switch
        {
            "authorization_code" => await apps.ExchangeCodeAsync(clientId, clientSecret, values.GetValueOrDefault("code"), values.GetValueOrDefault("redirect_uri"), values.GetValueOrDefault("code_verifier"), cancellationToken),
            "refresh_token" => await apps.RefreshAsync(clientId, clientSecret, values.GetValueOrDefault("refresh_token"), values.GetValueOrDefault("scope"), cancellationToken),
            _ => (null, new OAuthError("unsupported_grant_type", "Use authorization_code or refresh_token."))
        };
        if (error is not null)
        {
            return OAuthErrorResult(error);
        }

        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            access_token = grant!.AccessToken,
            token_type = "Bearer",
            scope = grant.Scopes,
            created_at = grant.CreatedUtc.ToUnixTimeSeconds(),
            expires_in = grant.ExpiresIn,
            refresh_token = grant.RefreshToken
        });
    }

    [HttpPost("/oauth/revoke")]
    [EnableRateLimiting(RateLimitPolicy)]
    public async Task<IActionResult> Revoke(CancellationToken cancellationToken)
    {
        var (values, _) = await ReadParametersAsync(cancellationToken);
        var (clientId, clientSecret) = ClientCredentials(values);
        var error = await apps.RevokeAsync(clientId, clientSecret, values.GetValueOrDefault("token"), cancellationToken);
        return error is null ? Ok(new { }) : OAuthErrorResult(error);
    }

    // ---- Settings: authorised apps and personal tokens (session sign-in only; apps can't reach these) ----

    [HttpGet("/api/settings/apps")]
    public async Task<IActionResult> AuthorisedApps(CancellationToken cancellationToken)
    {
        var user = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        return user is null ? Unauthorized() : Ok(await apps.ListAuthorisedAsync(user.Id, cancellationToken));
    }

    [HttpDelete("/api/settings/apps/{id:guid}")]
    public async Task<IActionResult> RevokeApp(Guid id, CancellationToken cancellationToken)
    {
        var user = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        return await apps.RevokeAppAsync(user.Id, id, cancellationToken) ? NoContent() : NotFound();
    }

    [HttpGet("/api/settings/tokens")]
    public async Task<IActionResult> PersonalTokens(CancellationToken cancellationToken)
    {
        var user = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        var tokens = await apps.ListPersonalAsync(user.Id, cancellationToken);
        return Ok(new
        {
            scopes = AppScopes.All.Select(x => new { scope = x.Scope, description = x.Description }),
            tokens = tokens.Select(x => new { id = x.Id, name = x.Name, scopes = AppScopes.Split(x.Scopes), createdUtc = x.CreatedUtc, lastUsedUtc = x.LastUsedUtc })
        });
    }

    [HttpPost("/api/settings/tokens")]
    public async Task<IActionResult> CreatePersonalToken([FromBody] CreatePersonalTokenRequest body, CancellationToken cancellationToken)
    {
        var user = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        var name = body.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > AppAuthorizations.MaxNameLength)
        {
            return BadRequest(new { error = $"Give the token a name, up to {AppAuthorizations.MaxNameLength} characters." });
        }

        if (body.Scopes is not { Length: > 0 } || !AppScopes.TryParse(string.Join(' ', body.Scopes), out var scopes))
        {
            return BadRequest(new { error = "Choose at least one scope from those listed." });
        }

        if (await apps.CreatePersonalAsync(user.Id, name, scopes, Request.Headers.Authorization, cancellationToken) is not var (token, raw))
        {
            return Unauthorized();
        }

        return Ok(new { id = token.Id, name = token.Name, scopes, createdUtc = token.CreatedUtc, token = raw });
    }

    [HttpDelete("/api/settings/tokens/{id:guid}")]
    public async Task<IActionResult> RevokePersonalToken(Guid id, CancellationToken cancellationToken)
    {
        var user = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        return await apps.RevokePersonalAsync(user.Id, id, cancellationToken) ? NoContent() : NotFound();
    }

    // ---- helpers ----

    private static ObjectResult OAuthErrorResult(OAuthError error) =>
        new(new { error = error.Error, error_description = error.Description })
        {
            StatusCode = error.Error == "invalid_client" ? StatusCodes.Status401Unauthorized : StatusCodes.Status400BadRequest
        };

    // OAuth clients send forms; Mastodon also takes JSON. redirect_uris may be one string (several separated by
    // whitespace, as Mastodon takes them) or a list.
    private async Task<(Dictionary<string, string?> Values, List<string> RedirectUris)> ReadParametersAsync(CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var redirectUris = new List<string>();
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(cancellationToken);
            foreach (var (key, value) in form)
            {
                var name = key.EndsWith("[]", StringComparison.Ordinal) ? key[..^2] : key;
                if (name == "redirect_uris")
                {
                    redirectUris.AddRange(value.SelectMany(SplitUris));
                }
                else
                {
                    values[name] = value.ToString();
                }
            }

            return (values, redirectUris);
        }

        if (Request.ContentLength is 0)
        {
            return (values, redirectUris);
        }

        try
        {
            using var document = await JsonDocument.ParseAsync(Request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (values, redirectUris);
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name == "redirect_uris")
                {
                    redirectUris.AddRange(property.Value.ValueKind == JsonValueKind.Array
                        ? property.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).SelectMany(x => SplitUris(x.GetString()))
                        : SplitUris(property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null));
                }
                else if (property.Value.ValueKind == JsonValueKind.Array)
                {
                    values[property.Name] = string.Join(' ', property.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()));
                }
                else
                {
                    values[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value.ToString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return (values, redirectUris);
    }

    private static IEnumerable<string> SplitUris(string? text) => (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    // The client's id and secret, from the body (client_secret_post) or HTTP Basic (client_secret_basic).
    private (string? Id, string? Secret) ClientCredentials(Dictionary<string, string?> values)
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim()));
                var colon = decoded.IndexOf(':');
                if (colon > 0)
                {
                    return (Uri.UnescapeDataString(decoded[..colon]), Uri.UnescapeDataString(decoded[(colon + 1)..]));
                }
            }
            catch (FormatException)
            {
            }
        }

        var secret = values.GetValueOrDefault("client_secret");
        return (values.GetValueOrDefault("client_id"), string.IsNullOrEmpty(secret) ? null : secret);
    }

    private static string WithQuery(string uri, params (string Key, string? Value)[] parameters)
    {
        var query = string.Join('&', parameters.Where(x => x.Value is not null).Select(x => $"{x.Key}={Uri.EscapeDataString(x.Value!)}"));
        return query.Length == 0 ? uri : uri + (uri.Contains('?') ? '&' : '?') + query;
    }
}

public sealed record AuthorizeDecision(
    [property: System.Text.Json.Serialization.JsonPropertyName("client_id")] string? ClientId,
    [property: System.Text.Json.Serialization.JsonPropertyName("redirect_uri")] string? RedirectUri,
    [property: System.Text.Json.Serialization.JsonPropertyName("scope")] string? Scope,
    [property: System.Text.Json.Serialization.JsonPropertyName("response_type")] string? ResponseType,
    [property: System.Text.Json.Serialization.JsonPropertyName("code_challenge")] string? CodeChallenge,
    [property: System.Text.Json.Serialization.JsonPropertyName("code_challenge_method")] string? CodeChallengeMethod,
    [property: System.Text.Json.Serialization.JsonPropertyName("state")] string? State,
    [property: System.Text.Json.Serialization.JsonPropertyName("approve")] bool Approve);

public sealed record CreatePersonalTokenRequest(string? Name, string[]? Scopes);
