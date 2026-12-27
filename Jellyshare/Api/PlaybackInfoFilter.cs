using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Jellyshare.Api;

/// <summary>
/// Rewrites the playback-info answer for friends' movies and episodes.
///
/// When the app can play the file as is and the friend runs Jellyshare, the source's address
/// becomes a fresh direct link to the friend, so apps built on jellyfin-web (web, Android phone,
/// desktop, LG/Samsung TV) stream straight from the friend. Native apps use /Videos/{id}/stream
/// instead; <see cref="DirectStreamRedirectFilter"/> redirects those.
///
/// Otherwise the source keeps its loopback address and is marked as not remote, so jellyfin-web
/// apps don't try to open 127.0.0.1 themselves and stream through this server instead.
///
/// It also notes who asked (<see cref="PlaybackGrants"/>), for apps that then stream without
/// sending their login. Subtitles are Jellyfin's business; nothing here touches them.
/// </summary>
public class PlaybackInfoFilter : IAsyncResultFilter
{
    private readonly PlaybackGrants _grants;

    public PlaybackInfoFilter(PlaybackGrants grants)
    {
        _grants = grants;
    }

    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: PlaybackInfoResponse { MediaSources: { } sources } response })
        {
            // A friend's user never gets a direct link minted with this server's registrations.
            var isFriend = ReshareRules.IsFriend(context.HttpContext.User);
            var viewer = Viewer.From(context.HttpContext.User);
            var ours = false;
            foreach (var source in sources)
            {
                if (!DirectRouter.TryParseStreamPath(source.Path, out _, out _))
                {
                    continue;
                }

                ours = true;
                var direct = source.SupportsDirectPlay && !isFriend ? DirectRouter.GetDirectUrl(source.Path, viewer?.App) : null;
                if (direct is not null)
                {
                    source.Path = direct;
                    source.IsRemote = true;
                }
                else
                {
                    source.IsRemote = false;
                }
            }

            if (ours && !isFriend && viewer is not null
                && Guid.TryParse(context.RouteData.Values["itemId"] as string, out var itemId))
            {
                _grants.Allow(itemId, viewer, response.PlaySessionId, PlaybackGrants.CallerOf(context.HttpContext), DateTimeOffset.UtcNow);
            }
        }

        return next();
    }
}
