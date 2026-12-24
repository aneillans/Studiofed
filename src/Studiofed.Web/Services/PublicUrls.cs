using Studiofed.Web.Options;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

/// <summary>
/// Builds the absolute URLs we publish to other servers: actor and post ids, collections, key ids, inboxes,
/// WebFinger and NodeInfo links. With Federation:PublicBaseUrl set they all start with it. Unset, they use
/// the request's scheme and host, which is wrong behind TLS termination (the request arrives as http), so
/// production sets it.
/// </summary>
public sealed class PublicUrls
{
    public const string BaseUrlError =
        "Federation:PublicBaseUrl must be an absolute http or https URL with no path, query or fragment, such as https://studiofed.example.";

    private readonly string? _baseUrl;
    private readonly Uri? _baseUri;
    private readonly string? _handleDomain;
    private readonly string? _webFingerDomain;

    public PublicUrls(IOptions<FederationOptions> options)
    {
        var value = options.Value;
        _baseUrl = NormalizeBaseUrl(value.PublicBaseUrl);
        _baseUri = _baseUrl is null ? null : new Uri(_baseUrl);
        _handleDomain = string.IsNullOrWhiteSpace(value.HandleDomain) ? null : value.HandleDomain.Trim();
        _webFingerDomain = string.IsNullOrWhiteSpace(value.WebFingerDomain) ? null : value.WebFingerDomain.Trim();
    }

    /// <summary>The configured base URL (scheme and authority, no trailing slash), or null to follow requests.</summary>
    public string? BaseUrl => _baseUrl;

    public string Base(HttpRequest request) => _baseUrl ?? $"{request.Scheme}://{request.Host}";

    /// <summary><paramref name="path"/> starts with a slash, such as /users/alice.</summary>
    public string Absolute(HttpRequest request, string path) => Base(request) + path;

    /// <summary>
    /// A local post's ActivityPub id: /posts/{id}, or for a post imported from Pixelfed the id it had there, so
    /// servers that hold it keep matching it.
    /// </summary>
    public string PostId(HttpRequest request, Models.ImagePost post) => post.LegacyUri ?? Absolute(request, $"/posts/{post.Id}");

    /// <summary>The domain in acct: handles: HandleDomain, else PublicBaseUrl's host, else the request's host.</summary>
    public string HandleDomain(HttpRequest request) => ConfiguredHandleDomain ?? request.Host.Host;

    /// <summary>The handle domain from configuration (Federation:HandleDomain, else PublicBaseUrl's host); null when neither is set.</summary>
    public string? ConfiguredHandleDomain => _handleDomain ?? _baseUri?.Host;

    /// <summary>The name in a local account's actor URL (/users/alice), or null for any other URL.</summary>
    public string? LocalUsernameOf(string? url, HttpRequest? request)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !(IsLocalHost(uri.Authority, request) || IsLocalHost(uri.Host, request)))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments is ["users", var name] && name != "inbox" ? Uri.UnescapeDataString(name) : null;
    }

    /// <summary>Whether <paramref name="host"/> names this server (as the request, the public URL or a configured domain).</summary>
    public bool IsLocalHost(string? host, HttpRequest? request)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        return Matches(request?.Host.Host)
            || Matches(request?.Host.Value)
            || Matches(_baseUri?.Host)
            || Matches(_baseUri?.Authority)
            || Matches(_handleDomain)
            || Matches(_webFingerDomain);

        bool Matches(string? candidate) => !string.IsNullOrEmpty(candidate) && string.Equals(host, candidate, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns "scheme://authority" for a valid base URL (trailing slash trimmed, host lowercased), null for a
    /// blank one, and throws <see cref="InvalidOperationException"/> otherwise.
    /// </summary>
    public static string? NormalizeBaseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.AbsolutePath != "/"
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || uri.UserInfo.Length > 0
            || trimmed.Contains('?')
            || trimmed.Contains('#'))
        {
            throw new InvalidOperationException($"{BaseUrlError} Got \"{value}\".");
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>Like <see cref="NormalizeBaseUrl"/>, but null for an invalid base URL instead of throwing.</summary>
    public static string? TryNormalizeBaseUrl(string? value)
    {
        try
        {
            return NormalizeBaseUrl(value);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static bool IsValidBaseUrl(string? value)
    {
        try
        {
            NormalizeBaseUrl(value);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}

public static class PublicUrlsServiceCollectionExtensions
{
    /// <summary>Binds Federation options, checks PublicBaseUrl when the app starts, and registers <see cref="PublicUrls"/>.</summary>
    public static IServiceCollection AddFederationOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FederationOptions>()
            .Bind(configuration.GetSection(FederationOptions.SectionName))
            .Validate(options => PublicUrls.IsValidBaseUrl(options.PublicBaseUrl), PublicUrls.BaseUrlError)
            .Validate(
                options => options.DeliveryBatchSize is >= 1 and <= 500
                    && options.DeliveryConcurrency is >= 1 and <= 64
                    && options.DeliveryPerHostConcurrency is >= 1 and <= 16
                    && options.DeliveryIdleSeconds is >= 1 and <= 300,
                "Federation:DeliveryBatchSize must be 1-500, DeliveryConcurrency 1-64, DeliveryPerHostConcurrency 1-16 and DeliveryIdleSeconds 1-300.")
            .ValidateOnStart();
        services.AddSingleton<PublicUrls>();
        return services;
    }
}
