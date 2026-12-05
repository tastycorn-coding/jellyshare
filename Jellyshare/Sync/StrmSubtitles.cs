using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Jellyshare.Remote;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// A friend's text subtitles (separate files and ones inside the video), listed inside the .strm
/// address itself (subs=...), so each movie or episode is one file. Nothing is downloaded ahead:
/// when someone picks one, this server fetches just that subtitle from the friend right then,
/// rather than reading the whole video across the internet to get it out.
///
/// In playback they appear with index <see cref="IndexOffset"/> + the friend's own index, well clear
/// of the streams Jellyfin itself knows about.
/// </summary>
public static class StrmSubtitles
{
    public const string ParamName = "subs";

    /// <summary>Added to the friend's subtitle index, so these never collide with Jellyfin's own streams.</summary>
    public const int IndexOffset = 10000;

    /// <summary>Formats an app may ask for; the friend's Jellyfin converts to them.</summary>
    public static readonly IReadOnlyDictionary<string, string> ContentTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["vtt"] = "text/vtt; charset=utf-8",
        ["srt"] = "application/x-subrip; charset=utf-8",
        ["ass"] = "text/x-ssa; charset=utf-8",
        ["ssa"] = "text/x-ssa; charset=utf-8",
        ["ttml"] = "application/ttml+xml; charset=utf-8",
        ["js"] = "application/json; charset=utf-8",
    };

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    /// <summary>The part to add to a .strm address ("&amp;subs=..."), or empty if there are none.</summary>
    public static string QueryPart(IEnumerable<RemoteStream>? subtitles)
    {
        var list = (subtitles ?? Enumerable.Empty<RemoteStream>())
            .Where(s => RemoteStream.SidecarExtension(s.Codec) is not null && s.Index >= 0 && s.Index < IndexOffset)
            .OrderBy(s => s.Index)
            .Select(s => new Entry
            {
                I = s.Index,
                C = RemoteStream.SidecarExtension(s.Codec)!,
                L = Clip(s.Language, 16),
                T = Clip(s.Title, 80),
                D = s.IsDefault,
                F = s.IsForced,
                H = s.IsHearingImpaired,
                M = !s.IsExternal,
            })
            .ToList();
        if (list.Count == 0)
        {
            return string.Empty;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(list, Json);
        return "&" + ParamName + "=" + Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Reads the subtitles listed in a .strm address. Anything unreadable counts as none.</summary>
    public static List<RemoteStream> Read(string? strmUrl)
    {
        var result = new List<RemoteStream>();
        var query = strmUrl?.IndexOf('?', StringComparison.Ordinal) ?? -1;
        if (query < 0)
        {
            return result;
        }

        foreach (var pair in strmUrl![(query + 1)..].Split('&'))
        {
            if (!pair.StartsWith(ParamName + "=", StringComparison.Ordinal))
            {
                continue;
            }

            var body = pair[(ParamName.Length + 1)..].Replace('-', '+').Replace('_', '/');
            body = body.PadRight(body.Length + ((4 - (body.Length % 4)) % 4), '=');
            try
            {
                var entries = JsonSerializer.Deserialize<List<Entry>>(Convert.FromBase64String(body), Json) ?? new List<Entry>();
                foreach (var e in entries.Where(e => e.I >= 0 && e.I < IndexOffset && RemoteStream.SidecarExtension(e.C) is not null))
                {
                    result.Add(new RemoteStream
                    {
                        Type = "Subtitle",
                        Index = e.I,
                        Codec = e.C,
                        Language = e.L,
                        Title = e.T,
                        IsExternal = !e.M,
                        IsDefault = e.D,
                        IsForced = e.F,
                        IsHearingImpaired = e.H,
                    });
                }
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                return new List<RemoteStream>();
            }
        }

        return result;
    }

    /// <summary>
    /// The format to offer an app for a subtitle: its own format if the app takes that as a separate
    /// file, else another text format it takes (the friend's Jellyfin converts), else WebVTT.
    /// </summary>
    public static string FormatFor(string codec, IEnumerable<SubtitleProfile>? profiles)
    {
        var external = (profiles ?? Enumerable.Empty<SubtitleProfile>())
            .Where(p => p.Method == SubtitleDeliveryMethod.External && p.Format is not null)
            .Select(p => p.Format!.ToLowerInvariant())
            .Where(ContentTypes.ContainsKey)
            .ToList();

        if (external.Contains(codec, StringComparer.OrdinalIgnoreCase))
        {
            return codec.ToLowerInvariant();
        }

        // Styled subtitles keep their styling where the app can show it.
        if (codec is "ass" or "ssa" && external.Contains(codec == "ass" ? "ssa" : "ass"))
        {
            return codec == "ass" ? "ssa" : "ass";
        }

        foreach (var preferred in new[] { "vtt", "srt", "ass", "ssa", "ttml" })
        {
            if (external.Contains(preferred))
            {
                return preferred;
            }
        }

        return "vtt";
    }

    /// <summary>
    /// For a text subtitle inside the video, as this server numbers it (from reading the file), the
    /// friend's number for the same subtitle: both read the same file, so the n-th text subtitle
    /// inside it is the same on both. Null if it isn't one, or the two lists don't line up.
    /// </summary>
    public static int? FriendIndexForInside(IEnumerable<MediaStream> localStreams, IEnumerable<RemoteStream> listed, int localIndex)
    {
        var local = localStreams
            .Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal && s.IsTextSubtitleStream)
            .OrderBy(s => s.Index)
            .ToList();
        var friend = listed.Where(s => !s.IsExternal).OrderBy(s => s.Index).ToList();
        var at = local.FindIndex(s => s.Index == localIndex);
        return at >= 0 && local.Count == friend.Count ? friend[at].Index : null;
    }

    /// <summary>
    /// Signs a subtitle address given out in playback info, so apps that load subtitles without
    /// logging in still get them, and nothing else can be fetched through it.
    /// </summary>
    public static string Sign(string secret, Guid itemId, int index) =>
        StreamSigner.Sign(secret, itemId, "subtitle/" + index.ToString(CultureInfo.InvariantCulture));

    public static bool Verify(string secret, Guid itemId, int index, string? signature) =>
        StreamSigner.Verify(secret, itemId, "subtitle/" + index.ToString(CultureInfo.InvariantCulture), signature);

    private static string? Clip(string? text, int length)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var cleaned = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > length ? cleaned[..length] : cleaned;
    }

    private sealed class Entry
    {
        public int I { get; set; }

        public string C { get; set; } = string.Empty;

        public string? L { get; set; }

        public string? T { get; set; }

        public bool D { get; set; }

        public bool F { get; set; }

        public bool H { get; set; }

        /// <summary>Gets or sets a value indicating whether it's inside the video rather than a separate file.</summary>
        public bool M { get; set; }
    }
}
