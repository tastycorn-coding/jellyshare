using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Jellyshare.Sharing;

/// <summary>Which addresses Jellyshare talks to, and which requests count as coming from this machine.</summary>
public static class NetworkRules
{
    /// <summary>Headers tunnels and reverse proxies add; a request made on this machine or network has none.</summary>
    private static readonly string[] ForwardingHeaders =
    {
        "Cf-Connecting-IP", "Cf-Ray", "True-Client-IP", "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto",
        "X-Original-For", "X-Real-IP", "Forwarded", "Via",
    };

    /// <summary>
    /// Addresses that may carry passwords or tokens: https, or plain http only to this
    /// machine or an address on your own network.
    /// </summary>
    public static bool IsSafeAddress(Uri uri)
    {
        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            return true;
        }

        return uri.Scheme == Uri.UriSchemeHttp && (uri.IsLoopback || IsLocalNetworkIp(uri.Host));
    }

    /// <summary>
    /// Whether a redirect from a friend's server may be followed while relaying video: to their own
    /// server, or to another public https server (friends of friends). Never to this machine or your
    /// home network, so a friend's server can't make yours fetch from devices there.
    /// </summary>
    public static bool IsSafeRedirect(Uri friendServer, Uri target)
    {
        if (IsSameServer(friendServer, target))
        {
            return true;
        }

        // A name can still lead into your network; ConnectToPublicAddressAsync checks where it leads.
        return target.Scheme == Uri.UriSchemeHttps
            && !target.IsLoopback
            && (!IPAddress.TryParse(target.Host.Trim('[', ']'), out var ip) || IsPublicAddress(ip));
    }

    /// <summary>Same scheme, host and port.</summary>
    public static bool IsSameServer(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    /// <summary>
    /// Opens a connection for a redirect to another server, only if its name leads to a public
    /// address. The address checked is the one connected to, so a name that changes its answer
    /// between the check and the connection gets nowhere.
    /// </summary>
    public static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var target = context.DnsEndPoint;
        var addresses = (await Dns.GetHostAddressesAsync(target.Host, cancellationToken).ConfigureAwait(false))
            .Where(IsPublicAddress)
            .ToArray();
        if (addresses.Length == 0)
        {
            throw new HttpRequestException(target.Host + " doesn't lead to a public address, so Jellyshare won't fetch from it.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, target.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// True for requests made on this machine by Jellyfin itself (its relay, ffmpeg, ffprobe).
    /// Tunnels and reverse proxies on the same machine also connect from loopback, so a request is
    /// refused if it carries any forwarding header or was addressed to anything but a loopback
    /// host name (a proxy passes on the public name people used).
    /// </summary>
    public static bool IsFromThisMachine(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (remote is null || !IPAddress.IsLoopback(remote) || WasForwarded(context))
        {
            return false;
        }

        var host = context.Request.Host.Host;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
    }

    /// <summary>
    /// True for a device on your own network that reached this server by a local address or name
    /// (192.168.1.5, localhost, nas, nas.local), not through a tunnel or proxy.
    /// </summary>
    public static bool IsFromHomeNetwork(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (remote is null || !IsLocalNetworkIp(remote) || WasForwarded(context))
        {
            return false;
        }

        var host = context.Request.Host.Host;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            return IsLocalNetworkIp(ip);
        }

        return host.Length > 0
            && (!host.Contains('.', StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase));
    }

    private static bool WasForwarded(HttpContext context) => ForwardingHeaders.Any(context.Request.Headers.ContainsKey);

    /// <summary>A private, link-local or loopback IP address literal (not a host name).</summary>
    public static bool IsLocalNetworkIp(string host) =>
        IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IsLocalNetworkIp(ip);

    /// <summary>
    /// An address out on the internet: not on your network, and not one of the ranges set aside for
    /// carriers, testing, multicast and so on.
    /// </summary>
    public static bool IsPublicAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IsLocalNetworkIp(ip))
        {
            return false;
        }

        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return !((b[0] == 100 && b[1] >= 64 && b[1] <= 127) // carrier networks, Tailscale
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19))
                || b[0] >= 224);
        }

        if (ip.IsIPv6Multicast || ip.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        // IPv6 addresses that stand for an IPv4 one (NAT64 64:ff9b::/96, 6to4 2002::/16): check that one.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b)
        {
            return IsPublicAddress(new IPAddress(b.AsSpan(12, 4)));
        }

        return b[0] != 0x20 || b[1] != 0x02 || IsPublicAddress(new IPAddress(b.AsSpan(2, 4)));
    }

    private static bool IsLocalNetworkIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        var b = ip.GetAddressBytes();
        return ip.AddressFamily == AddressFamily.InterNetwork
            ? b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || b[0] == 0
            : ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;
    }
}
