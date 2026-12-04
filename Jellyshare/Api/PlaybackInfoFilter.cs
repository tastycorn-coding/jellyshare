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
/// </summary>
public class PlaybackInfoFilter : IAsyncResultFilter
{
    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: PlaybackInfoResponse response })
        {
            // A friend's user never gets a direct link minted with this server's registrations.
            var friendUser = Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var userId)
                && ReshareRules.IsFriendUser(userId);

            foreach (var source in response.MediaSources)
            {
                if (!DirectRouter.TryParseStreamPath(source.Path, out _, out _))
                {
                    continue;
                }

                var direct = source.SupportsDirectPlay && !friendUser ? DirectRouter.GetDirectUrl(source.Path, context.HttpContext) : null;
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
        }

        return next();
    }
}
