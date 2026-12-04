using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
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
/// </summary>
public class DirectStreamRedirectFilter : IAsyncActionFilter
{
    private readonly ILibraryManager _libraryManager;
    private readonly FriendStreamProxy _proxy;

    public DirectStreamRedirectFilter(ILibraryManager libraryManager, FriendStreamProxy proxy)
    {
        _libraryManager = libraryManager;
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

    private IActionResult? GetResult(ActionExecutingContext context)
    {
        var values = context.RouteData.Values;
        if (!string.Equals(values["controller"] as string, "Videos", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var action = values["action"] as string;
        if (action != "GetVideoStream" && action != "GetVideoStreamByContainer")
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

        var direct = DirectRouter.GetDirectUrl(video.ShortcutPath, context.HttpContext);
        if (direct is not null)
        {
            return new RedirectResult(direct, permanent: false);
        }

        var friend = Plugin.Instance?.Configuration.Friends.FirstOrDefault(f => f.Id == friendId && f.Enabled);
        return friend is null ? null : new FriendStreamResult(_proxy, friend, remoteItemId);
    }
}
