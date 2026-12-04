using System;
using System.Threading.Tasks;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Jellyshare.Api;

/// <summary>
/// Friends' movies are .strm files pointing at this server's loopback address, so Jellyfin
/// reads them locally instead of looping out through Cloudflare and back.
///
/// Apps built on jellyfin-web (web, Android phone, desktop, LG/Samsung TV) play a remote
/// .strm's address directly, which fails for a loopback address on any other device. Marking
/// the source as not remote makes them check reachability first and fall back to
/// /Videos/{id}/stream on this server, which relays it.
/// Native apps already use /Videos/{id}/stream.
/// </summary>
public class PlaybackInfoFilter : IAsyncResultFilter
{
    public const string StreamPathMarker = "/Jellyshare/Stream/";

    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: PlaybackInfoResponse response })
        {
            foreach (var source in response.MediaSources)
            {
                if (source.Path is not null && source.Path.Contains(StreamPathMarker, StringComparison.OrdinalIgnoreCase))
                {
                    source.IsRemote = false;
                }
            }
        }

        return next();
    }
}
