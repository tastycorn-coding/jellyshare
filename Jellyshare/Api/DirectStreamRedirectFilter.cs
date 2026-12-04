using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Jellyshare.Api;

/// <summary>
/// Native apps play the original file through /Videos/{id}/stream?static=true. For a friend's
/// movie or episode, answer with a redirect to a fresh direct link, so the video comes straight
/// from the friend instead of being relayed by this server. Transcoded streams are left alone.
/// </summary>
public class DirectStreamRedirectFilter : IAsyncActionFilter
{
    private readonly ILibraryManager _libraryManager;

    public DirectStreamRedirectFilter(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var url = GetRedirect(context);
        if (url is not null)
        {
            context.Result = new RedirectResult(url, permanent: false);
            return Task.CompletedTask;
        }

        return next();
    }

    private string? GetRedirect(ActionExecutingContext context)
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
            || _libraryManager.GetItemById(itemId) is not Video { IsShortcut: true } video)
        {
            return null;
        }

        return DirectRouter.GetDirectUrl(video.ShortcutPath, context.HttpContext);
    }
}
