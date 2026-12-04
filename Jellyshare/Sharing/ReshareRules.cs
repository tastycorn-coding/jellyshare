using System;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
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
        Plugin.Instance?.Configuration.Peers.FirstOrDefault(p => p.UserId == userId && p.ShareFriendsLibraries);

    /// <summary>True if this user is one a friend's server logs in as (rather than someone using this server).</summary>
    public static bool IsPeerUser(Guid userId) =>
        Plugin.Instance?.Configuration.Peers.Any(p => p.UserId == userId) ?? false;

    /// <summary>
    /// True for a friend's user: one a friend's Jellyshare registered with, or one an invite
    /// created. They only reach friends' media through the friends-of-friends rules.
    /// </summary>
    public static bool IsFriendUser(Guid userId) =>
        IsPeerUser(userId) || (Plugin.Instance?.Configuration.InvitedUserIds.Contains(userId) ?? false);
}
