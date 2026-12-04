using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Copies of friends' separate subtitle files, written next to each .strm the way Jellyfin
/// expects them beside a video (Movie.eng.forced.srt), so every app sees them as usual.
///
/// Each Jellyshare folder keeps a list of the subtitle files Jellyshare wrote there. Only those
/// are ever replaced or deleted: subtitles you or a subtitle plugin add next to a .strm stay.
/// </summary>
public class SubtitleFiles
{
    /// <summary>Lists the subtitle files Jellyshare wrote in a folder, with where each came from.</summary>
    public const string ManifestFileName = ".jellyshare-subtitles";

    private readonly ILogger _logger;

    public SubtitleFiles(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// File name endings for an item's subtitles, in Jellyfin's naming: .title.language.default.forced.sdh.ext.
    /// Two subtitles that would get the same name are numbered.
    /// </summary>
    public static List<(string Suffix, RemoteStream Stream)> Suffixes(IEnumerable<RemoteStream>? subtitles)
    {
        var result = new List<(string, RemoteStream)>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in (subtitles ?? Enumerable.Empty<RemoteStream>()).OrderBy(s => s.Index))
        {
            var extension = RemoteStream.SidecarExtension(sub.Codec);
            if (extension is null)
            {
                continue;
            }

            var tokens = new List<string>();
            var title = TitleToken(sub.Title);
            if (title.Length > 0)
            {
                tokens.Add(title);
            }

            var language = new string((sub.Language ?? string.Empty).Where(char.IsAsciiLetter).Take(8).ToArray()).ToLowerInvariant();
            if (language.Length > 0 && language != "und")
            {
                tokens.Add(language);
            }

            if (sub.IsDefault)
            {
                tokens.Add("default");
            }

            if (sub.IsForced)
            {
                tokens.Add("forced");
            }

            if (sub.IsHearingImpaired)
            {
                tokens.Add("sdh");
            }

            var stem = string.Concat(tokens.Select(t => "." + t));
            var suffix = stem + "." + extension;
            for (var n = 2; !used.Add(suffix); n++)
            {
                suffix = string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}", stem, n, extension);
            }

            result.Add((suffix, sub));
        }

        return result;
    }

    /// <summary>
    /// The subtitle files one item should have: path relative to its Jellyshare folder -> source.
    /// <paramref name="strmRelative"/> is the .strm's path relative to the same folder.
    /// </summary>
    public static void AddWanted(Dictionary<string, SubtitleSource> wanted, string strmRelative, FriendServer friend, string itemId, bool viaFriend, IEnumerable<RemoteStream>? subtitles)
    {
        var stem = Path.ChangeExtension(strmRelative, null);
        foreach (var (suffix, stream) in Suffixes(subtitles))
        {
            wanted.TryAdd(stem + suffix, new SubtitleSource(friend.Id, itemId, viaFriend, stream));
        }
    }

    /// <summary>
    /// Brings one Jellyshare folder's subtitle files in line with <paramref name="wanted"/>:
    /// deletes the ones Jellyshare wrote that are no longer wanted (except those of friends
    /// <paramref name="keepFilesOf"/> says to keep, such as offline ones) and returns the ones to
    /// download. A file already there that Jellyshare didn't write is left alone and not replaced.
    /// </summary>
    public List<SubtitleDownload> Reconcile(string folder, IReadOnlyDictionary<string, SubtitleSource> wanted, Func<Guid, bool> keepFilesOf, ISet<string> changedFolders)
    {
        var downloads = new List<SubtitleDownload>();
        if (!Directory.Exists(folder))
        {
            return downloads;
        }

        var manifest = ReadManifest(folder);
        var kept = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var removed = false;

        foreach (var (relative, key) in manifest)
        {
            var path = Path.Combine(folder, relative);
            var stillWanted = wanted.TryGetValue(relative, out var source) && source.Key == key;
            if (stillWanted || (!wanted.ContainsKey(relative) && SubtitleSource.TryGetFriend(key, out var owner) && keepFilesOf(owner)))
            {
                if (File.Exists(path))
                {
                    kept[relative] = key;
                }

                continue;
            }

            removed |= TryDelete(path, folder);
        }

        foreach (var (relative, source) in wanted)
        {
            if (kept.ContainsKey(relative))
            {
                continue;
            }

            // Ours from before (now from a different source) was deleted above; anything else there isn't ours.
            if (!File.Exists(Path.Combine(folder, relative)))
            {
                downloads.Add(new SubtitleDownload(folder, relative, source));
            }
        }

        if (removed || kept.Count != manifest.Count)
        {
            WriteManifest(folder, kept);
        }

        if (removed)
        {
            changedFolders.Add(folder);
        }

        return downloads;
    }

    /// <summary>Writes one downloaded subtitle file. Safe to call for several files at once.</summary>
    public static void Write(SubtitleDownload download, byte[] content)
    {
        var path = Path.Combine(download.Folder, download.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    /// <summary>Adds written files to their folders' lists. Call once, after the downloads.</summary>
    public void Record(IEnumerable<SubtitleDownload> written)
    {
        foreach (var group in written.GroupBy(d => d.Folder, StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(group.Key))
            {
                continue;
            }

            var manifest = ReadManifest(group.Key);
            foreach (var download in group)
            {
                manifest[download.RelativePath] = download.Source.Key;
            }

            WriteManifest(group.Key, manifest);
        }
    }

    private static Dictionary<string, string> ReadManifest(string folder)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(folder, ManifestFileName);
        if (!File.Exists(path))
        {
            return entries;
        }

        foreach (var line in File.ReadAllLines(path))
        {
            var tab = line.IndexOf('\t', StringComparison.Ordinal);
            if (tab <= 0)
            {
                continue;
            }

            var relative = line[..tab];

            // Never follow a list entry out of its folder.
            if (Path.IsPathRooted(relative) || relative.Split('/', '\\').Contains(".."))
            {
                continue;
            }

            entries[relative] = line[(tab + 1)..];
        }

        return entries;
    }

    private void WriteManifest(string folder, Dictionary<string, string> entries)
    {
        var path = Path.Combine(folder, ManifestFileName);
        try
        {
            if (entries.Count == 0)
            {
                File.Delete(path);
                return;
            }

            File.WriteAllLines(path, entries.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase).Select(e => e.Key + "\t" + e.Value));
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Jellyshare: could not update {File}", path);
        }
    }

    private bool TryDelete(string path, string folder)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);

            // A season folder left empty by the last subtitle in it.
            var parent = Path.GetDirectoryName(path);
            if (parent is not null
                && !string.Equals(Path.TrimEndingDirectorySeparator(parent), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase)
                && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent);
            }

            return true;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Jellyshare: could not remove {File}", path);
            return false;
        }
    }

    private static string TitleToken(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        // Dots separate the parts of the name, so none inside the title.
        var cleaned = SyncPlanner.SafeName(title.Replace('.', ' '));
        cleaned = cleaned == "Untitled" ? string.Empty : cleaned;
        return cleaned.Length > 60 ? cleaned[..60].Trim() : cleaned;
    }
}

/// <summary>Where a subtitle file comes from: a friend's item and the subtitle's index on their server.</summary>
public sealed record SubtitleSource(Guid FriendId, string ItemId, bool ViaFriend, RemoteStream Stream)
{
    /// <summary>Gets what the folder's list records, so a file is fetched again when its source changes.</summary>
    public string Key => string.Format(CultureInfo.InvariantCulture, "{0:N}/{1}/{2}/{3}", FriendId, ItemId, Stream.Index, ViaFriend ? "via" : "direct");

    public static bool TryGetFriend(string key, out Guid friendId)
    {
        var slash = key.IndexOf('/', StringComparison.Ordinal);
        friendId = Guid.Empty;
        return slash > 0 && Guid.TryParseExact(key[..slash], "N", out friendId);
    }
}

/// <summary>A subtitle file to fetch into a Jellyshare folder.</summary>
public sealed record SubtitleDownload(string Folder, string RelativePath, SubtitleSource Source);
