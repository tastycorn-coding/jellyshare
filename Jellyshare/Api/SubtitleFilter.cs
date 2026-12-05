using System;
using System.Globalization;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Jellyfin.Plugin.Jellyshare.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Jellyshare.Api;

/// <summary>
/// Answers Jellyfin's subtitle address for the friend's subtitles <see cref="PlaybackInfoFilter"/>
/// added (index <see cref="StrmSubtitles.IndexOffset"/> and up): fetched from the friend right
/// then, in the format asked for. Every other subtitle request is left to Jellyfin.
/// </summary>
public class SubtitleFilter : IAsyncActionFilter
{
    private readonly ILibraryManager _libraryManager;
    private readonly FriendSubtitles _subtitles;

    public SubtitleFilter(ILibraryManager libraryManager, FriendSubtitles subtitles)
    {
        _libraryManager = libraryManager;
        _subtitles = subtitles;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var values = context.RouteData.Values;
        if (!string.Equals(values["controller"] as string, "Subtitle", StringComparison.OrdinalIgnoreCase)
            || values["action"] is not ("GetSubtitle" or "GetSubtitleWithTicks")
            || !int.TryParse(values["routeIndex"] as string, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || !Guid.TryParse(values["routeItemId"] as string, out var itemId)
            || _libraryManager.GetItemById(itemId) is not Video { IsShortcut: true } video
            || !DirectRouter.TryParseStreamPath(video.ShortcutPath, out _, out _))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var format = values["routeFormat"] as string ?? "vtt";
        if (index < StrmSubtitles.IndexOffset)
        {
            // Jellyfin's own number for a text subtitle inside the friend's video (an app that
            // remembered it, or read it from the item's details): getting it out here would mean
            // reading the whole video across the internet. Ask the friend for theirs instead.
            // Jellyfin has already checked this request like any of its own.
            var friendIndex = StrmSubtitles.FriendIndexForInside(video.GetMediaStreams(), StrmSubtitles.Read(video.ShortcutPath), index);
            if (friendIndex is null)
            {
                await next().ConfigureAwait(false);
                return;
            }

            context.Result = await _subtitles.ServeAsync(video, friendIndex.Value, format, context.HttpContext.RequestAborted).ConfigureAwait(false);
            return;
        }

        // The address in playback info is signed; friends' users never get one
        // (DirectStreamRedirectFilter refuses them anything about Jellyshare items).
        var secret = Plugin.Instance?.Configuration.SigningSecret;
        if (string.IsNullOrEmpty(secret) || !StrmSubtitles.Verify(secret, itemId, index, context.HttpContext.Request.Query["jsig"]))
        {
            context.Result = new Microsoft.AspNetCore.Mvc.NotFoundResult();
            return;
        }

        context.Result = await _subtitles.ServeAsync(video, index - StrmSubtitles.IndexOffset, format, context.HttpContext.RequestAborted).ConfigureAwait(false);
    }
}
