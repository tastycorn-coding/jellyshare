using System;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Jellyshare.Sharing;

/// <summary>Which addresses Jellyshare talks to, and which requests count as coming from this machine.</summary>
public static class NetworkRules
{
    /// <summary>
    /// Addresses that may carry passwords, tokens or invite codes: https, or plain http only to this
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
        if (string.Equals(target.Scheme, friendServer.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(target.Host, friendServer.Host, StringComparison.OrdinalIgnoreCase)
            && target.Port == friendServer.Port)
        {
            return true;
        }

        return target.Scheme == Uri.UriSchemeHttps
            && !target.IsLoopback
            && !string.Equals(target.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            && !IsLocalNetworkIp(target.Host);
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
        if (remote is null || !IPAddress.IsLoopback(remote))
        {
            return false;
        }

        var headers = context.Request.Headers;
        foreach (var name in new[] { "Cf-Connecting-IP", "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Real-IP", "Forwarded", "Via" })
        {
            if (headers.ContainsKey(name))
            {
                return false;
            }
        }

        var host = context.Request.Host.Host;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
    }

    /// <summary>A private, link-local or loopback IP address literal (not a host name).</summary>
    public static bool IsLocalNetworkIp(string host)
    {
        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            return false;
        }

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
