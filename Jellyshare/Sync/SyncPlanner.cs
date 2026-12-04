using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Decides what to import, with no file or network access, so the rules can be tested directly.
/// Call friends in priority order with one shared "claimed" set: whatever you own is claimed first,
/// then each friend only gets what nobody above them has.
/// </summary>
public static class SyncPlanner
{
    // ---------------------------------------------------------------- movies

    /// <summary>
    /// Plans one friend's movies into <paramref name="wanted"/> (movie folder name -> source).
    /// <paramref name="viaFriend"/> marks movies the friend passes on from their own friends;
    /// plan those after every direct friend, so direct friends win.
    /// Returns how many were added.
    /// </summary>
    public static int PlanMovies(IEnumerable<RemoteItem> movies, HashSet<string> claimed, Dictionary<string, MovieSource> wanted, out int duplicates, bool viaFriend = false)
    {
        duplicates = 0;
        var added = 0;

        foreach (var movie in movies.Where(IsPlayableRemote))
        {
            var keys = TitleKeys(movie.GetProviderId("Tmdb"), movie.GetProviderId("Imdb"), null, movie.Name, movie.ProductionYear);
            if (keys.Any(claimed.Contains))
            {
                duplicates++;
                continue;
            }

            var folderName = TitleFolderName(movie.Name, movie.ProductionYear, movie.GetProviderId("Tmdb"), null, movie.GetProviderId("Imdb"));
            if (wanted.TryAdd(folderName, new MovieSource(movie.Id, viaFriend, movie.ExternalSubtitles())))
            {
                claimed.UnionWith(keys);
                added++;
            }
        }

        return added;
    }

    // ---------------------------------------------------------------- shows

    /// <summary>
    /// Adds one friend's wanted episodes to <paramref name="plan"/>. Returns how many were added.
    /// </summary>
    public static int PlanEpisodes(IEnumerable<RemoteItem> series, IEnumerable<RemoteItem> episodes, HashSet<string> claimed, FriendServer friend, ShowPlan plan, out int duplicates, bool viaFriend = false)
    {
        duplicates = 0;
        var added = 0;
        var seriesById = new Dictionary<string, RemoteItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in series)
        {
            seriesById.TryAdd(s.Id, s);
        }

        // Stable order: by show, season, episode, so the same copy wins each sync.
        var ordered = episodes
            .Where(IsPlayableRemote)
            .Where(e => e.SeriesId is not null && e.ParentIndexNumber is not null && e.IndexNumber is not null)
            .OrderBy(e => e.SeriesId, StringComparer.Ordinal)
            .ThenBy(e => e.ParentIndexNumber)
            .ThenBy(e => e.IndexNumber);

        foreach (var episode in ordered)
        {
            if (!seriesById.TryGetValue(episode.SeriesId!, out var show))
            {
                continue;
            }

            var seriesKeys = TitleKeys(show.GetProviderId("Tmdb"), show.GetProviderId("Imdb"), show.GetProviderId("Tvdb"), show.Name, show.ProductionYear);
            var keys = EpisodeKeys(seriesKeys, episode.ParentIndexNumber!.Value, episode.IndexNumber!.Value, episode.IndexNumberEnd, episode.GetProviderId("Tvdb"), episode.GetProviderId("Imdb"));
            if (keys.Any(claimed.Contains))
            {
                duplicates++;
                continue;
            }

            var showFolder = plan.FolderFor(seriesKeys, () => TitleFolderName(show.Name, show.ProductionYear, show.GetProviderId("Tmdb"), show.GetProviderId("Tvdb"), show.GetProviderId("Imdb")));
            var relative = Path.Combine(SeasonFolderName(episode.ParentIndexNumber.Value), EpisodeFileName(show.Name, episode) + ".strm");
            if (!plan.TryAdd(showFolder, relative, friend, episode.Id, viaFriend, episode.ExternalSubtitles()))
            {
                continue; // same file already planned (a duplicate on their own server)
            }

            claimed.UnionWith(keys);
            added++;
        }

        return added;
    }

    public static string SeasonFolderName(int season) =>
        season == 0 ? "Specials" : string.Format(CultureInfo.InvariantCulture, "Season {0:00}", season);

    public static string EpisodeFileName(string seriesName, RemoteItem episode)
    {
        var name = string.Format(CultureInfo.InvariantCulture, "{0} S{1:00}E{2:00}", SafeName(seriesName), episode.ParentIndexNumber, episode.IndexNumber);
        if (episode.IndexNumberEnd is int end && end > episode.IndexNumber)
        {
            name += string.Format(CultureInfo.InvariantCulture, "-E{0:00}", end);
        }

        return name;
    }

    // ---------------------------------------------------------------- identity keys

    /// <summary>
    /// Identity keys for a movie or show. Provider ids when known; title+year only as a fallback.
    /// </summary>
    public static List<string> TitleKeys(string? tmdb, string? imdb, string? tvdb, string? name, int? year)
    {
        var keys = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(tmdb))
        {
            keys.Add("tmdb:" + tmdb.Trim());
        }

        if (!string.IsNullOrWhiteSpace(imdb))
        {
            keys.Add("imdb:" + imdb.Trim());
        }

        if (!string.IsNullOrWhiteSpace(tvdb))
        {
            keys.Add("tvdb:" + tvdb.Trim());
        }

        if (keys.Count == 0 && !string.IsNullOrWhiteSpace(name))
        {
            keys.Add("title:" + name.Trim().ToLowerInvariant() + "|" + year?.ToString(CultureInfo.InvariantCulture));
        }

        return keys;
    }

    /// <summary>
    /// Keys for an episode: every show key Ã— every episode number it covers, plus the episode's own ids.
    /// A double episode (E01-E02) claims both numbers, so neither half is imported separately.
    /// </summary>
    public static List<string> EpisodeKeys(List<string> seriesKeys, int season, int episode, int? episodeEnd, string? tvdb, string? imdb)
    {
        var last = episodeEnd is int end && end > episode ? end : episode;
        var keys = new List<string>();
        foreach (var sk in seriesKeys)
        {
            for (var n = episode; n <= last; n++)
            {
                keys.Add(string.Format(CultureInfo.InvariantCulture, "{0}|s{1}e{2}", sk, season, n));
            }
        }

        if (!string.IsNullOrWhiteSpace(tvdb))
        {
            keys.Add("ep-tvdb:" + tvdb.Trim());
        }

        if (!string.IsNullOrWhiteSpace(imdb))
        {
            keys.Add("ep-imdb:" + imdb.Trim());
        }

        return keys;
    }

    // ---------------------------------------------------------------- naming

    /// <summary>Skips virtual (missing) items and items that are themselves someone's .strm.</summary>
    public static bool IsPlayableRemote(RemoteItem item) =>
        !string.Equals(item.LocationType, "Virtual", StringComparison.OrdinalIgnoreCase)
        && !(item.Path is not null && item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase));

    public static string TitleFolderName(string name, int? year, string? tmdb, string? tvdb, string? imdb)
    {
        var sb = new StringBuilder(SafeName(name));
        if (year is int y)
        {
            sb.Append(CultureInfo.InvariantCulture, $" ({y})");
        }

        // Jellyfin reads these tags from folder names, so metadata matches the right title.
        if (tvdb is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $" [tvdbid-{SafeName(tvdb)}]");
        }
        else if (tmdb is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $" [tmdbid-{SafeName(tmdb)}]");
        }
        else if (imdb is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $" [imdbid-{SafeName(imdb)}]");
        }

        return sb.ToString();
    }

    /// <summary>
    /// The loopback address a .strm holds. Friend-of-a-friend items carry via=1, so this server
    /// never passes them on again. The friend's separate subtitle files are listed in it too
    /// (subs=...), so one file holds the video and its subtitles; see <see cref="StrmSubtitles"/>.
    /// </summary>
    public static string StrmUrl(string streamBase, FriendServer friend, string remoteItemId, string signingSecret, bool viaFriend = false, IEnumerable<RemoteStream>? subtitles = null) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "{0}/Jellyshare/Stream/{1:N}/{2}?sig={3}{4}{5}",
            streamBase,
            friend.Id,
            Uri.EscapeDataString(remoteItemId),
            StreamSigner.Sign(signingSecret, friend.Id, remoteItemId),
            viaFriend ? "&" + Sharing.ReshareRules.ViaFriendFlag : string.Empty,
            StrmSubtitles.QueryPart(subtitles));

    public static string SafeName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? string.Empty).Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim().TrimEnd('.');
        return cleaned.Length == 0 ? "Untitled" : cleaned;
    }
}

/// <summary>A planned movie: the friend's item id, whether it comes from their friend, and its separate subtitles.</summary>
public sealed record MovieSource(string ItemId, bool ViaFriend, IReadOnlyList<RemoteStream>? Subtitles = null);

/// <summary>A planned episode file: which friend's item it plays, whether it comes from their friend, and its separate subtitles.</summary>
public sealed record EpisodeSource(FriendServer Friend, string ItemId, bool ViaFriend, IReadOnlyList<RemoteStream>? Subtitles = null);

/// <summary>Show folder -> (path inside the show -> which friend's episode).</summary>
public sealed class ShowPlan
{
    private readonly Dictionary<string, string> _folderBySeriesKey = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, Dictionary<string, EpisodeSource>> Shows { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One folder per show, even when friends tag it differently (one has a TVDB id, another
    /// only TMDB): the first folder planned for any of its ids is reused.
    /// </summary>
    public string FolderFor(List<string> seriesKeys, Func<string> newName)
    {
        var folder = seriesKeys.Select(k => _folderBySeriesKey.GetValueOrDefault(k)).FirstOrDefault(f => f is not null) ?? newName();
        foreach (var key in seriesKeys)
        {
            _folderBySeriesKey.TryAdd(key, folder);
        }

        return folder;
    }

    public bool TryAdd(string showFolder, string relative, FriendServer friend, string itemId, bool viaFriend = false, IReadOnlyList<RemoteStream>? subtitles = null)
    {
        if (!Shows.TryGetValue(showFolder, out var files))
        {
            files = new Dictionary<string, EpisodeSource>(StringComparer.OrdinalIgnoreCase);
            Shows[showFolder] = files;
        }

        return files.TryAdd(relative, new EpisodeSource(friend, itemId, viaFriend, subtitles));
    }
}
