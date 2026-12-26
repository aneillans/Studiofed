using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Studiofed.Web.Options;

namespace Studiofed.Web.Middleware;

/// <summary>
/// The client's address behind proxies. Only X-Forwarded-For entries added by trusted proxies (see
/// <see cref="NetworkOptions"/>) are believed, so rate limits can't be dodged by sending a made-up header.
/// </summary>
public static class ClientNetwork
{
    public static ForwardedHeadersOptions ForwardedHeaders(NetworkOptions network)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
            // Every trusted hop is walked (ingress, then the SPA's nginx), not just the nearest.
            ForwardLimit = null
        };

        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var cidr in network.Trusted())
        {
            options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(cidr.Trim()));
        }

        return options;
    }

    /// <summary>The partition key for per-client rate limits: the connection's address after forwarded headers.</summary>
    public static string Address(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        // An IPv6 client can pick any address in its /64, so the /64 is what's limited.
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            address = new IPAddress(bytes);
        }

        return address.ToString();
    }
}
