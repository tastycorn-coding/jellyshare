using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.Jellyshare.Sharing;

/// <summary>
/// Friends of friends: A watches B, B watches C. B may pass C's movies and episodes on to A when
///  - C allows it for B (<see cref="SharePeer.AllowReshare"/> on C, seen by B as <see cref="FriendServer.AllowsReshare"/>),
///  - B chose to share friends' libraries with A (<see cref="SharePeer.ShareFriendsLibraries"/> on B),
///  - the item came straight from C, not itself from a friend of a friend (one step, never further),
///  - C can serve direct links, so video always goes C -> A without passing through B.
/// </summary>
public static class ReshareRules
{
    /// <summary>Query flag on .strm addresses for items that came through a friend from their friend.</summary>
    public const string ViaFriendFlag = "via=1";

    /// <summary>
    /// For one of this server's Jellyshare items, the friend it comes from if it may be passed on.
    /// </summary>
    public static bool TryGetReshareOrigin(BaseItem item, out FriendServer origin)
    {
        origin = null!;
        if (item is not Video { IsShortcut: true } video
            || video.ShortcutPath is null
            || video.ShortcutPath.Contains(ViaFriendFlag, StringComparison.OrdinalIgnoreCase)
            || !DirectRouter.TryParseStreamPath(video.ShortcutPath, out var friendId, out _))
        {
            return false;
        }

        var friend = Plugin.Instance?.Configuration.Friends.FirstOrDefault(f => f.Id == friendId && f.Enabled);
        if (friend is null || !friend.AllowsReshare || !DirectRouter.CanLinkDirectly(friend))
        {
            return false;
        }

        origin = friend;
        return true;
    }

    /// <summary>The registration of a user from a friend's server that gets friends' libraries passed on.</summary>
    public static SharePeer? PeerSharingFriendsLibraries(Guid userId) =>
        Plugin.Instance?.Configuration.Peers.FirstOrDefault(p => !p.IsKey && p.UserId == userId && p.ShareFriendsLibraries);

    /// <summary>
    /// True for a friend's server or user, rather than someone using this server: a user a friend's
    /// Jellyshare registered with, or any request made by a Jellyshare, which also covers one you
    /// revoked or that couldn't register because direct links are off here. They only reach
    /// friends' media through the friends-of-friends rules.
    /// </summary>
    public static bool IsFriend(ClaimsPrincipal user) =>
        IsFriend(user, Plugin.Instance?.Configuration.Peers ?? Enumerable.Empty<SharePeer>());

    /// <summary>
    /// As above. Keys don't count: they have no user, and neither do requests with one of
    /// Jellyfin's own API keys, which would otherwise look like them.
    /// </summary>
    public static bool IsFriend(ClaimsPrincipal user, IEnumerable<SharePeer> peers) =>
        string.Equals(user.FindFirst("Jellyfin-Client")?.Value, FriendClient.ClientName, StringComparison.OrdinalIgnoreCase)
        || (TryGetUserId(user, out var userId) && peers.Any(p => !p.IsKey && p.UserId == userId));

    /// <summary>
    /// The user a request is logged in as; false without a login. An API key counts as a login but
    /// has no user, so its id is empty.
    /// </summary>
    public static bool TryGetUserId(ClaimsPrincipal user, out Guid userId) =>
        Guid.TryParse(user.FindFirst("Jellyfin-UserId")?.Value, out userId);
}
