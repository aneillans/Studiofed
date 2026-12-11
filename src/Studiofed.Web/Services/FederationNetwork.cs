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
    public static SocketsHttpHandler CreateHandler(bool allowLocalNetwork)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = true,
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
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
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
                || (bytes[0] & 0xFE) == 0xFC); // fc00::/7 unique local
        }

        var b = address.GetAddressBytes();
        return b[0] switch
        {
            0 or 10 or 127 => false,
            100 when b[1] >= 64 && b[1] <= 127 => false,  // 100.64.0.0/10 carrier-grade NAT
            169 when b[1] == 254 => false,                // link-local, including cloud metadata
            172 when b[1] >= 16 && b[1] <= 31 => false,
            192 when b[1] == 168 => false,
            192 when b[1] == 0 && b[2] == 0 => false,
            198 when b[1] == 18 || b[1] == 19 => false,   // benchmarking
            >= 224 => false,                              // multicast and reserved
            _ => true
        };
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
