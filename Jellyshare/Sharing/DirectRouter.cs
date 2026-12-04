using System;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Jellyshare.Sharing;

/// <summary>
/// Decides, per playback request, whether an app goes straight to the friend's server or
/// relays through this one.
/// </summary>
public static class DirectRouter
{
    public const string StreamPathMarker = "/Jellyshare/Stream/";

    /// <summary>
    /// Reads the friend and remote item from one of our loopback .strm addresses.
    /// </summary>
    public static bool TryParseStreamPath(string? path, out Guid friendId, out string remoteItemId)
    {
        friendId = Guid.Empty;
        remoteItemId = string.Empty;
        if (path is null)
        {
            return false;
        }

        var at = path.IndexOf(StreamPathMarker, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return false;
        }

        var rest = path[(at + StreamPathMarker.Length)..];
        var query = rest.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0)
        {
            rest = rest[..query];
        }

        var parts = rest.Split('/');
        if (parts.Length != 2 || !Guid.TryParse(parts[0], out friendId))
        {
            return false;
        }

        remoteItemId = Uri.UnescapeDataString(parts[1]);
        return remoteItemId.Length > 0;
    }

    /// <summary>
    /// Returns a fresh direct link to the friend for this app, or null to relay.
    /// </summary>
    public static string? GetDirectUrl(string? streamPath, HttpContext httpContext)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.SendAppsDirect || !TryParseStreamPath(streamPath, out var friendId, out var remoteItemId))
        {
            return null;
        }

        var friend = config.Friends.FirstOrDefault(f => f.Id == friendId && f.Enabled);
        if (friend is null || !CanLinkDirectly(friend) || IsRelayOnlyApp(config, httpContext))
        {
            return null;
        }

        return DirectLinks.Create(friend, remoteItemId, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// The friend runs Jellyshare and registered us. Tunnels behind Cloudflare Access need headers
    /// apps can't send, so those always relay.
    /// </summary>
    public static bool CanLinkDirectly(FriendServer friend) =>
        !string.IsNullOrEmpty(friend.PeerId)
        && !string.IsNullOrEmpty(friend.PeerSecret)
        && string.IsNullOrEmpty(friend.CfAccessClientId);

    private static bool IsRelayOnlyApp(PluginConfiguration config, HttpContext httpContext)
    {
        if (string.IsNullOrWhiteSpace(config.RelayOnlyApps))
        {
            return false;
        }

        var client = httpContext.User.FindFirst("Jellyfin-Client")?.Value;
        if (string.IsNullOrEmpty(client))
        {
            return false;
        }

        return config.RelayOnlyApps
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(app => client.Contains(app, StringComparison.OrdinalIgnoreCase));
    }
}
