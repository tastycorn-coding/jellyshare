using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Jellyfin.Plugin.Jellyshare.Sync;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Remote;

/// <summary>
/// Fetches a friend's subtitle the moment someone picks it, and keeps it a short while so seeking,
/// restarting or a second viewer don't fetch it again. Nothing is stored on disk.
/// </summary>
public class FriendSubtitles
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(30);
    private const int MaxKept = 200;

    private readonly FriendClient _client;
    private readonly ILogger<FriendSubtitles> _logger;
    private readonly ConcurrentDictionary<string, (byte[] Content, DateTime Until)> _kept = new(StringComparer.Ordinal);

    public FriendSubtitles(FriendClient client, ILogger<FriendSubtitles> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <summary>
    /// One subtitle of a Jellyshare item, in <paramref name="format"/>. <paramref name="remoteIndex"/>
    /// is the friend's own index and must be one the item's .strm lists.
    /// </summary>
    public async Task<IActionResult> ServeAsync(Video video, int remoteIndex, string format, CancellationToken cancellationToken)
    {
        format = format.ToLowerInvariant() switch
        {
            "subrip" => "srt",
            "webvtt" => "vtt",
            var f => f,
        };
        if (!StrmSubtitles.ContentTypes.TryGetValue(format, out var contentType)
            || !DirectRouter.TryParseStreamPath(video.ShortcutPath, out var friendId, out var remoteItemId)
            || !StrmSubtitles.Read(video.ShortcutPath).Any(s => s.Index == remoteIndex))
        {
            return new NotFoundResult();
        }

        var friend = Plugin.Instance?.Configuration.Friends.FirstOrDefault(f => f.Id == friendId && f.Enabled);
        if (friend is null)
        {
            return new NotFoundResult();
        }

        var viaFriend = video.ShortcutPath!.Contains(ReshareRules.ViaFriendFlag, StringComparison.OrdinalIgnoreCase);
        var key = string.Format(CultureInfo.InvariantCulture, "{0:N}/{1}/{2}/{3}/{4}", friendId, remoteItemId, remoteIndex, format, viaFriend);
        var now = DateTime.UtcNow;
        if (!_kept.TryGetValue(key, out var hit) || hit.Until < now)
        {
            try
            {
                var content = await _client.FetchSubtitleAsync(friend, remoteItemId, remoteIndex, format, viaFriend, cancellationToken).ConfigureAwait(false);
                hit = (content, now + KeepFor);
                Keep(key, hit, now);
                _logger.LogInformation("Jellyshare: fetched subtitle {Index} of {Item} from {Friend} as {Format} ({Bytes} bytes)", remoteIndex, remoteItemId, friend.Name, format, content.Length);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogInformation(ex, "Jellyshare: could not fetch subtitle {Index} of {Item} from {Friend}", remoteIndex, remoteItemId, friend.Name);
                return new StatusCodeResult(StatusCodes.Status502BadGateway);
            }
        }

        return new SubtitleContentResult(hit.Content, contentType);
    }

    private void Keep(string key, (byte[] Content, DateTime Until) entry, DateTime now)
    {
        if (_kept.Count >= MaxKept)
        {
            foreach (var old in _kept.Where(e => e.Value.Until < now).Select(e => e.Key).ToList())
            {
                _kept.TryRemove(old, out _);
            }

            // Still full: drop the ones closest to expiring.
            foreach (var old in _kept.OrderBy(e => e.Value.Until).Take(Math.Max(0, _kept.Count - MaxKept + 1)).Select(e => e.Key).ToList())
            {
                _kept.TryRemove(old, out _);
            }
        }

        _kept[key] = entry;
    }

    /// <summary>The subtitle text, never sniffed as anything else.</summary>
    private sealed class SubtitleContentResult : FileContentResult
    {
        public SubtitleContentResult(byte[] content, string contentType)
            : base(content, contentType)
        {
        }

        public override Task ExecuteResultAsync(ActionContext context)
        {
            context.HttpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return base.ExecuteResultAsync(context);
        }
    }
}
