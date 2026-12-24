using System.Net;
using System.Net.Sockets;

namespace Studiofed.Web.Services;

/// <summary>
/// Keeps federation HTTP requests (actor and WebFinger lookups, deliveries) off the server's own network.
/// Handles and actor URLs come from anyone, so without this a lookup for @x@169.254.169.254 or an actor
/// whose inbox is http://postgres:5432 would make the server call internal services. The check runs when
/// the connection opens, after DNS resolution, so a name that later resolves somewhere private is caught too.
/// </summary>
public static class FederationNetwork
{
    /// <summary>The HttpClient for fetching from other servers.</summary>
    public const string FetchClient = "federation";

    /// <summary>The HttpClient for sending activities. A signature covers one host and path, so it doesn't follow redirects.</summary>
    public const string DeliveryClient = "federation-delivery";

    /// <summary>The largest response read into memory. Images are streamed, with limits of their own.</summary>
    public const int MaxResponseBytes = 1_000_000;

    public static void Configure(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        client.MaxResponseContentBufferSize = MaxResponseBytes;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Studiofed (+https://github.com/aneillans/Studiofed)");
    }

    public static SocketsHttpHandler CreateHandler(bool allowLocalNetwork, bool followRedirects = true)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = followRedirects,
            MaxAutomaticRedirections = 3
        };

        if (!allowLocalNetwork)
        {
            handler.ConnectCallback = ConnectToPublicAddressAsync;
        }

        return handler;
    }

    public static bool IsPublic(IPAddress address)
    {
        // IPv6 forms that carry an IPv4 address are judged by that address: NAT64 and 6to4 gateways, and the
        // IPv4-mapped and IPv4-compatible forms, would otherwise reach 10.x or 169.254.169.254 through an IPv6 name.
        if (EmbeddedIPv4(address) is { } embedded)
        {
            address = embedded;
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast) || address.Equals(IPAddress.IPv6None))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast
                || (bytes[0] & 0xFE) == 0xFC                                       // fc00::/7 unique local
                || (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00) // 2001::/32 Teredo
                || (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8) // 2001:db8::/32 documentation
                || (bytes[0] == 0x01 && bytes[1] == 0x00 && bytes.Skip(2).Take(6).All(b => b == 0))); // 100::/64 discard
        }

        var b = address.GetAddressBytes();
        return b[0] switch
        {
            0 or 10 or 127 => false,
            100 when b[1] >= 64 && b[1] <= 127 => false,  // 100.64.0.0/10 carrier-grade NAT
            169 when b[1] == 254 => false,                // link-local, including cloud metadata
            172 when b[1] >= 16 && b[1] <= 31 => false,
            192 when b[1] == 168 => false,
            192 when b[1] == 0 && b[2] is 0 or 2 => false, // 192.0.0.0/24 IETF, 192.0.2.0/24 documentation
            192 when b[1] == 88 && b[2] == 99 => false,   // 6to4 relay anycast
            198 when b[1] == 18 || b[1] == 19 => false,   // benchmarking
            198 when b[1] == 51 && b[2] == 100 => false,  // documentation
            203 when b[1] == 0 && b[2] == 113 => false,   // documentation
            >= 224 => false,                              // multicast and reserved
            _ => true
        };
    }

    /// <summary>
    /// The IPv4 address inside an IPv6 one, where the IPv6 form only carries it: IPv4-mapped (::ffff:a.b.c.d),
    /// IPv4-compatible (::a.b.c.d), NAT64 (64:ff9b::/96 and the local-use 64:ff9b:1::/48) and 6to4 (2002::/16).
    /// </summary>
    public static IPAddress? EmbeddedIPv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        var firstTwelveZero = bytes.Take(12).All(x => x == 0);
        // ::a.b.c.d, but not :: or ::1, which are judged as IPv6.
        if (firstTwelveZero && (bytes[12] | bytes[13] | bytes[14]) != 0)
        {
            return new IPAddress(bytes[12..16]);
        }

        // 64:ff9b::/96, the well-known NAT64 prefix.
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b && bytes.Skip(4).Take(8).All(x => x == 0))
        {
            return new IPAddress(bytes[12..16]);
        }

        // 64:ff9b:1::/48, NAT64 for local use: the IPv4 address sits in the last four bytes.
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b && bytes[4] == 0x00 && bytes[5] == 0x01)
        {
            return new IPAddress(bytes[12..16]);
        }

        // 2002:AABB:CCDD::/48, 6to4: the IPv4 address follows the prefix.
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
        {
            return new IPAddress(bytes[2..6]);
        }

        return null;
    }

    private static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);

        var target = addresses.FirstOrDefault(IsPublic)
            ?? throw new HttpRequestException($"Refusing to connect to {host}: it resolves only to private or local addresses.");

        var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(target, context.DnsEndPoint.Port), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
