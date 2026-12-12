namespace Studiofed.Web.Options;

/// <summary>Where requests come from: which proxies' X-Forwarded-For is believed.</summary>
public sealed class NetworkOptions
{
    public const string SectionName = "Network";

    /// <summary>
    /// The default trusted proxies: loopback and private ranges, where an ingress or the SPA's nginx sits in a
    /// container network. A client on the internet can't connect from one, so it can't pose as a proxy.
    /// </summary>
    public static readonly string[] PrivateNetworks =
        ["127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "::1/128", "fc00::/7"];

    /// <summary>
    /// Networks (CIDR) whose X-Forwarded-For is trusted. The client address is the last one in the header that isn't
    /// in one of them, so whatever a client puts at the front of the header is ignored. Empty means
    /// <see cref="PrivateNetworks"/>.
    /// </summary>
    public string[] TrustedProxies { get; set; } = [];

    /// <summary>
    /// Also trust Cloudflare's edge (<see cref="CloudflareNetworks"/>), for a site proxied through Cloudflare.
    /// Without it, everyone reaching the site through one Cloudflare edge shares that edge's rate limits.
    /// </summary>
    public bool TrustCloudflare { get; set; }

    /// <summary>Cloudflare's published ranges (cloudflare.com/ips-v4 and ips-v6, December 2026).</summary>
    public static readonly string[] CloudflareNetworks =
    [
        "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18",
        "108.162.192.0/18", "190.93.240.0/20", "188.114.96.0/20", "197.234.240.0/22", "198.41.128.0/17",
        "162.158.0.0/15", "104.16.0.0/13", "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22",
        "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32", "2405:b500::/32", "2405:8100::/32",
        "2a06:98c0::/29", "2c0f:f248::/32"
    ];

    /// <summary>Every network trusted as a proxy, as configured.</summary>
    public IEnumerable<string> Trusted()
        => (TrustedProxies is { Length: > 0 } configured ? configured : PrivateNetworks)
            .Concat(TrustCloudflare ? CloudflareNetworks : []);
}
