using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Jellyfin.Plugin.Jellyshare.Sync;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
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
/// The friend's separate subtitles listed in the .strm are added as subtitle choices, in a format
/// the app takes; <see cref="SubtitleFilter"/> fetches one from the friend when it's picked.
/// </summary>
public class PlaybackInfoFilter : IAsyncActionFilter, IAsyncResultFilter
{
    private const string ProfilesKey = "Jellyshare.SubtitleProfiles";

    /// <summary>Remembers which subtitle formats the app said it takes (its device profile).</summary>
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionArguments.TryGetValue("playbackInfoDto", out var dto) && dto is not null
            && dto.GetType().GetProperty("DeviceProfile")?.GetValue(dto) is DeviceProfile profile)
        {
            context.HttpContext.Items[ProfilesKey] = profile.SubtitleProfiles;
        }

        return next();
    }

    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: PlaybackInfoResponse response })
        {
            // A friend's user never gets a direct link minted with this server's registrations.
            var friendUser = Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var userId)
                && ReshareRules.IsFriendUser(userId);
            var profiles = context.HttpContext.Items[ProfilesKey] as IEnumerable<SubtitleProfile>;
            var token = context.HttpContext.User.FindFirst("Jellyfin-Token")?.Value;
            Guid.TryParse(context.RouteData.Values["itemId"] as string, out var itemId);

            foreach (var source in response.MediaSources)
            {
                if (!DirectRouter.TryParseStreamPath(source.Path, out _, out _))
                {
                    continue;
                }

                if (!friendUser && itemId != Guid.Empty)
                {
                    AddSubtitles(source, itemId, profiles, token);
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

    private static void AddSubtitles(MediaSourceInfo source, Guid itemId, IEnumerable<SubtitleProfile>? profiles, string? token)
    {
        var secret = Plugin.Instance?.Configuration.SigningSecret;
        var subtitles = StrmSubtitles.Read(source.Path);
        if (subtitles.Count == 0 || string.IsNullOrEmpty(secret))
        {
            return;
        }

        var streams = (source.MediaStreams ?? new List<MediaStream>()).ToList();

        // Text subtitles inside the video: Jellyfin would read the friend's whole file across the
        // internet to get them out (minutes). The friend's own copies, listed in the .strm, take
        // their place; the same file lists them in the same order. Image subtitles (PGS) stay,
        // since only Jellyfin can draw those onto the video.
        var friendInside = subtitles.Where(s => !s.IsExternal).OrderBy(s => s.Index).ToList();
        if (friendInside.Count > 0)
        {
            var localInside = streams
                .Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal && s.IsTextSubtitleStream)
                .OrderBy(s => s.Index)
                .ToList();
            if (source.DefaultSubtitleStreamIndex is int chosen && localInside.Any(s => s.Index == chosen))
            {
                source.DefaultSubtitleStreamIndex = StrmSubtitles.FriendIndexForInside(streams, subtitles, chosen) is int friendIndex
                    ? StrmSubtitles.IndexOffset + friendIndex
                    : -1;
            }

            streams.RemoveAll(localInside.Contains);
        }

        foreach (var sub in subtitles)
        {
            var index = StrmSubtitles.IndexOffset + sub.Index;
            if (streams.Any(s => s.Index == index))
            {
                continue;
            }

            var format = StrmSubtitles.FormatFor(sub.Codec ?? "srt", profiles);
            var url = string.Format(
                CultureInfo.InvariantCulture,
                "/Videos/{0:N}/{1}/Subtitles/{2}/Stream.{3}?jsig={4}{5}",
                itemId,
                Uri.EscapeDataString(source.Id ?? itemId.ToString("N")),
                index,
                format,
                StrmSubtitles.Sign(secret, itemId, index),
                string.IsNullOrEmpty(token) ? string.Empty : "&ApiKey=" + Uri.EscapeDataString(token));

            streams.Add(new MediaStream
            {
                Type = MediaStreamType.Subtitle,
                Index = index,
                Codec = sub.Codec,
                Language = sub.Language,
                Title = sub.Title,
                IsDefault = sub.IsDefault,
                IsForced = sub.IsForced,
                IsHearingImpaired = sub.IsHearingImpaired,
                IsExternal = true,
                SupportsExternalStream = true,
                DeliveryMethod = SubtitleDeliveryMethod.External,
                DeliveryUrl = url,
                IsExternalUrl = false,
            });
        }

        source.MediaStreams = streams;
    }
}
