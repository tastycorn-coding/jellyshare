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
/// Converted (transcoded) streams are left to Jellyfin.
///
/// It also decides who may stream friends' media at all:
///  - A friend's server asking for an item this server got from its own friend (friends of friends)
///    is redirected to the owner, never relayed, and refused everything else about such items.
///  - Jellyfin's stream addresses work without a login. For friends' media, a request without one
///    must belong to a playback one of your users started (<see cref="PlaybackGrants"/>), or come
///    from a device on your own network.
/// </summary>
public class DirectStreamRedirectFilter : IAsyncActionFilter
{
    /// <summary>Route values that name the item a request is about, across Jellyfin's controllers.</summary>
    private static readonly string[] ItemRouteKeys = { "itemId", "routeItemId", "id" };

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly FriendStreamProxy _proxy;
    private readonly PlaybackGrants _grants;

    public DirectStreamRedirectFilter(ILibraryManager libraryManager, IUserManager userManager, FriendStreamProxy proxy, PlaybackGrants grants)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _proxy = proxy;
        _grants = grants;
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

    private IActionResult? GetResult(ActionExecutingContext context)
    {
        var values = context.RouteData.Values;
        var isVideoStream = IsController(values["controller"], "Videos") && values["action"] is "GetVideoStream" or "GetVideoStreamByContainer";
        var isAudioStream = IsController(values["controller"], "Audio") && values["action"] is "GetAudioStream" or "GetAudioStreamByContainer";
        var isFriend = ReshareRules.IsFriend(context.HttpContext.User);

        // Nearly every request to the server ends here.
        if (!isVideoStream && !isAudioStream && !isFriend)
        {
            return null;
        }

        if (FindJellyshareVideo(context, out var isRouteItem) is not { } video
            || !DirectRouter.TryParseStreamPath(video.ShortcutPath, out var friendId, out var remoteItemId))
        {
            return null;
        }

        var query = context.HttpContext.Request.Query;
        var isOriginalFile = isVideoStream && isRouteItem && string.Equals(query["static"], "true", StringComparison.OrdinalIgnoreCase);

        // Friends' users: everything about friends' media is refused (playback info, converting,
        // HLS, subtitles, details), except the original file, which follows the friends-of-friends
        // rules. Sharing a library that holds Jellyshare's folders must not pass friends' media on
        // behind the owner's back.
        if (isFriend)
        {
            return isOriginalFile
                && ReshareRules.TryGetUserId(context.HttpContext.User, out var friendUserId)
                && ReshareRules.PeerSharingFriendsLibraries(friendUserId) is not null
                && ReshareRules.TryGetReshareOrigin(video, out var origin)
                    ? new RedirectResult(DirectLinks.Create(origin, remoteItemId, DateTimeOffset.UtcNow, reshare: true), permanent: false)
                    : new StatusCodeResult(StatusCodes.Status403Forbidden);
        }

        if (GetViewer(context) is not { } viewer)
        {
            return new UnauthorizedResult();
        }

        if (!isOriginalFile)
        {
            return null; // converting is Jellyfin's job
        }

        // Only items they can see. An API key or a device on your network has no user to check.
        if (viewer.UserId != Guid.Empty && (_userManager.GetUserById(viewer.UserId) is not { } user || !video.IsVisibleStandalone(user)))
        {
            return new NotFoundResult();
        }

        // Relay to a device we know nothing about: an old TV may not manage a redirect to https.
        var direct = viewer == Viewer.AtHome ? null : DirectRouter.GetDirectUrl(video.ShortcutPath, viewer.App);
        if (direct is not null)
        {
            return new RedirectResult(direct, permanent: false);
        }

        var friend = Plugin.Instance?.Configuration.Friends.FirstOrDefault(f => f.Id == friendId && f.Enabled);
        return friend is null ? null : new FriendStreamResult(_proxy, friend, remoteItemId);
    }

    /// <summary>
    /// Who is streaming: the logged-in user, or without a login the user whose playback this is, or
    /// a device on your own network. Null for anyone else.
    /// </summary>
    private Viewer? GetViewer(ActionExecutingContext context)
    {
        var http = context.HttpContext;
        var viewer = Viewer.From(http.User);
        if (viewer is null && Guid.TryParse(context.RouteData.Values["itemId"] as string, out var itemId))
        {
            viewer = _grants.Use(itemId, http.Request.Query["playSessionId"], PlaybackGrants.CallerOf(http), DateTimeOffset.UtcNow);
        }

        return viewer ?? (NetworkRules.IsFromHomeNetwork(http) ? Viewer.AtHome : null);
    }

    /// <summary>
    /// The Jellyshare item a request is about: named in its route, or picked as the version to play.
    /// </summary>
    private Video? FindJellyshareVideo(ActionExecutingContext context, out bool isRouteItem)
    {
        isRouteItem = true;
        foreach (var key in ItemRouteKeys)
        {
            if (JellyshareVideo(context.RouteData.Values[key] as string) is { } video)
            {
                return video;
            }
        }

        isRouteItem = false;
        return JellyshareVideo(context.HttpContext.Request.Query["mediaSourceId"]);
    }

    private Video? JellyshareVideo(string? id) =>
        Guid.TryParse(id, out var itemId)
        && itemId != Guid.Empty
        && _libraryManager.GetItemById(itemId) is Video { IsShortcut: true } video
        && DirectRouter.TryParseStreamPath(video.ShortcutPath, out _, out _)
            ? video
            : null;

    private static bool IsController(object? value, string name) =>
        string.Equals(value as string, name, StringComparison.OrdinalIgnoreCase);
}
