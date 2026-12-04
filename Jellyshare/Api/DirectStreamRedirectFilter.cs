using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Jellyshare.Api;

/// <summary>
/// Apps play the original file through /Videos/{id}/stream?static=true. For a friend's movie or
/// episode:
///  - if a direct link is allowed, redirect the app to it, so the video comes straight from the friend;
///  - otherwise relay the friend's file to the app here, rather than letting Jellyfin fetch it
///    from this plugin over loopback first (one hop and one copy fewer).
/// A friend's server asking for an item this server got from its own friend (friends of friends)
/// is always redirected to the owner, never relayed, so that video never passes through here.
/// Converted (transcoded) streams are left to Jellyfin.
/// </summary>
public class DirectStreamRedirectFilter : IAsyncActionFilter
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly FriendStreamProxy _proxy;

    public DirectStreamRedirectFilter(ILibraryManager libraryManager, IUserManager userManager, FriendStreamProxy proxy)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _proxy = proxy;
    }

    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var result = GetResult(context);
        if (result is not null)
        {
            context.Result = result;
            return Task.CompletedTask;
        }

        return next();
    }

    /// <summary>Route values that name the item a request is about, across Jellyfin's controllers.</summary>
    private static readonly string[] ItemRouteKeys = { "itemId", "routeItemId", "id" };

    private IActionResult? GetResult(ActionExecutingContext context)
    {
        var values = context.RouteData.Values;
        var isStaticStreamRoute = string.Equals(values["controller"] as string, "Videos", StringComparison.OrdinalIgnoreCase)
            && values["action"] is "GetVideoStream" or "GetVideoStreamByContainer";

        // Friends' users: everything about friends' media is refused (playback info, converting,
        // HLS, subtitles, details), except the original-file route below, which follows the
        // friends-of-friends rules. Sharing a library that holds Jellyshare's folders must not
        // pass friends' media on behind the owner's back.
        if (!isStaticStreamRoute && IsFriendUserAskingForJellyshareItem(context))
        {
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        }

        if (!isStaticStreamRoute)
        {
            return null;
        }

        var query = context.HttpContext.Request.Query;
        if (!string.Equals(query["static"], "true", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(values["itemId"] as string, out var itemId)
            || _libraryManager.GetItemById(itemId) is not Video { IsShortcut: true } video
            || !DirectRouter.TryParseStreamPath(video.ShortcutPath, out var friendId, out var remoteItemId))
        {
            return null;
        }

        if (!Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var userId))
        {
            return null; // let Jellyfin answer
        }

        // A friend's server fetching an item we got from our friend: redirect to the owner, or refuse.
        if (ReshareRules.IsFriendUser(userId))
        {
            if (ReshareRules.PeerSharingFriendsLibraries(userId) is null || !ReshareRules.TryGetReshareOrigin(video, out var origin))
            {
                return new StatusCodeResult(StatusCodes.Status403Forbidden);
            }

            return new RedirectResult(DirectLinks.Create(origin, remoteItemId, DateTimeOffset.UtcNow, reshare: true), permanent: false);
        }

        // Someone using this server: only items they can see.
        var user = _userManager.GetUserById(userId);
        if (user is null || !video.IsVisibleStandalone(user))
        {
            return new NotFoundResult();
        }

        var direct = DirectRouter.GetDirectUrl(video.ShortcutPath, context.HttpContext);
        if (direct is not null)
        {
            return new RedirectResult(direct, permanent: false);
        }

        var friend = Plugin.Instance?.Configuration.Friends.FirstOrDefault(f => f.Id == friendId && f.Enabled);
        return friend is null ? null : new FriendStreamResult(_proxy, friend, remoteItemId);
    }

    private bool IsFriendUserAskingForJellyshareItem(ActionExecutingContext context)
    {
        if (!Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var userId)
            || !ReshareRules.IsFriendUser(userId))
        {
            return false;
        }

        foreach (var key in ItemRouteKeys)
        {
            if (context.RouteData.Values[key] is string raw
                && Guid.TryParse(raw, out var id)
                && _libraryManager.GetItemById(id) is Video { IsShortcut: true } video
                && DirectRouter.TryParseStreamPath(video.ShortcutPath, out _, out _))
            {
                return true;
            }
        }

        return false;
    }
}
