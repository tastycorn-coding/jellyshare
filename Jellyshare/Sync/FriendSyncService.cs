using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Mirrors friends' movies and episodes into the Jellyshare folders as .strm files.
/// Priority: your own copy, then friends in list order. Movies are matched whole;
/// shows are matched per episode, so friends fill only the episodes you're missing.
/// </summary>
public class FriendSyncService
{
    /// <summary>Marker file in every movie or show folder Jellyshare creates. Only marked folders are ever touched.</summary>
    public const string MarkerFileName = ".jellyshare";

    private readonly ILibraryManager _libraryManager;
    private readonly IServerApplicationHost _appHost;
    private readonly FriendClient _friendClient;
    private readonly NewMediaVisibility _visibility;
    private readonly ILogger<FriendSyncService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public FriendSyncService(ILibraryManager libraryManager, IServerApplicationHost appHost, FriendClient friendClient, NewMediaVisibility visibility, ILogger<FriendSyncService> logger)
    {
        _libraryManager = libraryManager;
        _appHost = appHost;
        _friendClient = friendClient;
        _visibility = visibility;
        _logger = logger;
    }

    public async Task<SyncSummary> SyncAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Jellyshare is not loaded.");
        var config = plugin.Configuration;
        var summary = new SyncSummary();

        var movieRoot = FullPathOrNull(config.LibraryPath);
        var showRoot = FullPathOrNull(config.ShowsLibraryPath);
        if (movieRoot is null && showRoot is null)
        {
            summary.Messages.Add("Set a Jellyshare movies folder, shows folder, or both first.");
            return summary;
        }

        if (movieRoot is not null && showRoot is not null && (IsInside(movieRoot, showRoot) || IsInside(showRoot, movieRoot)))
        {
            summary.Messages.Add("The movies and shows folders must be separate, not one inside the other.");
            return summary;
        }

        // Loopback, so Jellyfin reads friends' files locally rather than out through Cloudflare and back.
        var streamBase = _appHost.GetLocalApiUrl("127.0.0.1", "http").TrimEnd('/');
        var ourRoots = new[] { movieRoot, showRoot }.OfType<string>().ToArray();

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var root in ourRoots)
            {
                Directory.CreateDirectory(root);
            }

            // Everything you own already "claims" its keys, so friends' copies of it are skipped.
            var claimedMovies = movieRoot is null ? new HashSet<string>() : GetLocalMovieKeys(ourRoots);
            var claimedEpisodes = showRoot is null ? new HashSet<string>() : GetLocalEpisodeKeys(ourRoots);

            var friends = config.Friends.Where(f => f.Enabled).ToList();

            for (var i = 0; i < friends.Count; i++)
            {
                var friend = friends[i];
                FriendCatalog catalog;
                try
                {
                    catalog = await FetchCatalogAsync(friend, movieRoot is not null, showRoot is not null, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Offline friend: leave their existing files alone rather than wiping them.
                    _logger.LogWarning(ex, "Jellyshare: could not reach {Friend}", friend.Name);
                    friend.LastSyncResult = "Could not reach server: " + ex.Message;
                    summary.Messages.Add($"{friend.Name}: could not reach server ({ex.Message})");
                    continue;
                }

                // Direct links: picks up a friend who installed Jellyshare since, or a revoked registration.
                try
                {
                    await _friendClient.EnsurePeerAsync(friend, _appHost.SystemId, _appHost.FriendlyName, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    _logger.LogInformation(ex, "Jellyshare: direct-link check with {Friend} failed", friend.Name);
                }

                var parts = new List<string>();
                if (movieRoot is not null)
                {
                    var r = SyncMovies(Path.Combine(movieRoot, FriendFolder(friend)), catalog.Movies, claimedMovies, friend, config, streamBase);
                    parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} movies ({1} you or a higher friend already have)", r.Kept, r.Duplicates));
                    summary.Changed |= r.Changed;
                }

                if (showRoot is not null)
                {
                    var r = SyncEpisodes(Path.Combine(showRoot, FriendFolder(friend)), catalog, claimedEpisodes, friend, config, streamBase);
                    parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} episodes ({1} you or a higher friend already have)", r.Kept, r.Duplicates));
                    summary.Changed |= r.Changed;
                }

                // Items already in the library; new ones are handled as Jellyfin adds them.
                await _visibility.ApplyAsync(friend, cancellationToken).ConfigureAwait(false);

                friend.LastSync = DateTime.UtcNow;
                friend.LastSyncResult = "Sharing " + string.Join(", ", parts) + ". "
                    + (DirectRouter.CanLinkDirectly(friend) ? "Apps stream directly from them." : "Video relays through this server.");
                summary.Messages.Add($"{friend.Name}: {friend.LastSyncResult}");

                progress?.Report(100.0 * (i + 1) / Math.Max(1, friends.Count));
            }

            // Friends that were removed or disabled: delete their folders.
            var keep = new HashSet<string>(friends.Select(FriendFolder), StringComparer.OrdinalIgnoreCase);
            foreach (var root in ourRoots)
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    if (!keep.Contains(Path.GetFileName(dir)))
                    {
                        summary.Changed |= RemoveMarkedFoldersExcept(dir, new HashSet<string>()) > 0;
                        TryDeleteIfEmpty(dir);
                    }
                }
            }

            plugin.SaveConfiguration();

            if (summary.Changed)
            {
                _libraryManager.QueueLibraryScan();
            }

            return summary;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<FriendCatalog> FetchCatalogAsync(FriendServer friend, bool movies, bool shows, CancellationToken cancellationToken)
    {
        var catalog = new FriendCatalog();
        if (movies)
        {
            catalog.Movies = await _friendClient.GetItemsAsync(friend, "Movie", cancellationToken).ConfigureAwait(false);
        }

        if (shows)
        {
            catalog.Series = await _friendClient.GetItemsAsync(friend, "Series", cancellationToken).ConfigureAwait(false);
            catalog.Episodes = await _friendClient.GetItemsAsync(friend, "Episode", cancellationToken).ConfigureAwait(false);
        }

        return catalog;
    }

    // ---------------------------------------------------------------- movies

    private SyncResult SyncMovies(string friendDir, List<RemoteItem> movies, HashSet<string> claimed, FriendServer friend, PluginConfiguration config, string streamBase)
    {
        var result = new SyncResult();
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var movie in movies.Where(IsPlayableRemote))
        {
            var keys = TitleKeys(movie.GetProviderId("Tmdb"), movie.GetProviderId("Imdb"), null, movie.Name, movie.ProductionYear);
            if (keys.Any(claimed.Contains))
            {
                result.Duplicates++;
                continue;
            }

            claimed.UnionWith(keys);

            var folderName = TitleFolderName(movie.Name, movie.ProductionYear, movie.GetProviderId("Tmdb"), null, movie.GetProviderId("Imdb"));
            if (!wanted.Add(folderName))
            {
                continue; // two of the friend's movies map to one folder name; keep the first
            }

            var movieDir = Path.Combine(friendDir, folderName);
            result.Changed |= EnsureMarkedFolder(movieDir, friend);
            result.Changed |= WriteStrm(Path.Combine(movieDir, folderName + ".strm"), friend, movie.Id, config, streamBase);
            result.Kept++;
        }

        result.Changed |= RemoveMarkedFoldersExcept(friendDir, wanted) > 0;
        return result;
    }

    // ---------------------------------------------------------------- shows

    private SyncResult SyncEpisodes(string friendDir, FriendCatalog catalog, HashSet<string> claimed, FriendServer friend, PluginConfiguration config, string streamBase)
    {
        var result = new SyncResult();
        var seriesById = catalog.Series.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

        // Show folder name -> wanted .strm paths relative to that folder.
        var wanted = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        // Stable order: by show, season, episode, so the same episode wins each sync.
        var episodes = catalog.Episodes
            .Where(IsPlayableRemote)
            .Where(e => e.SeriesId is not null && e.ParentIndexNumber is not null && e.IndexNumber is not null)
            .OrderBy(e => e.SeriesId, StringComparer.Ordinal)
            .ThenBy(e => e.ParentIndexNumber)
            .ThenBy(e => e.IndexNumber);

        foreach (var episode in episodes)
        {
            if (!seriesById.TryGetValue(episode.SeriesId!, out var series))
            {
                continue;
            }

            var seriesKeys = TitleKeys(series.GetProviderId("Tmdb"), series.GetProviderId("Imdb"), series.GetProviderId("Tvdb"), series.Name, series.ProductionYear);
            var keys = EpisodeKeys(seriesKeys, episode.ParentIndexNumber!.Value, episode.IndexNumber!.Value, episode.IndexNumberEnd, episode.GetProviderId("Tvdb"), episode.GetProviderId("Imdb"));
            if (keys.Any(claimed.Contains))
            {
                result.Duplicates++;
                continue;
            }

            claimed.UnionWith(keys);

            var showFolder = TitleFolderName(series.Name, series.ProductionYear, series.GetProviderId("Tmdb"), series.GetProviderId("Tvdb"), series.GetProviderId("Imdb"));
            var relative = Path.Combine(SeasonFolderName(episode.ParentIndexNumber.Value), EpisodeFileName(series.Name, episode) + ".strm");

            if (!wanted.TryGetValue(showFolder, out var files))
            {
                files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                wanted[showFolder] = files;
            }

            if (!files.Add(relative))
            {
                continue;
            }

            var showDir = Path.Combine(friendDir, showFolder);
            result.Changed |= EnsureMarkedFolder(showDir, friend);
            result.Changed |= WriteStrm(Path.Combine(showDir, relative), friend, episode.Id, config, streamBase);
            result.Kept++;
        }

        // Whole shows no longer wanted.
        result.Changed |= RemoveMarkedFoldersExcept(friendDir, new HashSet<string>(wanted.Keys, StringComparer.OrdinalIgnoreCase)) > 0;

        // Single episodes no longer wanted (friend deleted it, or you now have it).
        foreach (var (showFolder, files) in wanted)
        {
            result.Changed |= RemoveStrmFilesExcept(Path.Combine(friendDir, showFolder), files) > 0;
        }

        return result;
    }

    private static string SeasonFolderName(int season) =>
        season == 0 ? "Specials" : string.Format(CultureInfo.InvariantCulture, "Season {0:00}", season);

    private static string EpisodeFileName(string seriesName, RemoteItem episode)
    {
        var name = string.Format(CultureInfo.InvariantCulture, "{0} S{1:00}E{2:00}", SafeName(seriesName), episode.ParentIndexNumber, episode.IndexNumber);
        if (episode.IndexNumberEnd is int end && end > episode.IndexNumber)
        {
            name += string.Format(CultureInfo.InvariantCulture, "-E{0:00}", end);
        }

        return name;
    }

    // ---------------------------------------------------------------- what you own

    private HashSet<string> GetLocalMovieKeys(string[] ourRoots)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in LocalItems(BaseItemKind.Movie, ourRoots))
        {
            keys.UnionWith(TitleKeys(ProviderId(item, "Tmdb"), ProviderId(item, "Imdb"), null, item.Name, item.ProductionYear));
        }

        return keys;
    }

    private HashSet<string> GetLocalEpisodeKeys(string[] ourRoots)
    {
        var seriesKeys = new Dictionary<Guid, List<string>>();
        foreach (var series in LocalItems(BaseItemKind.Series, Array.Empty<string>()))
        {
            seriesKeys[series.Id] = TitleKeys(ProviderId(series, "Tmdb"), ProviderId(series, "Imdb"), ProviderId(series, "Tvdb"), series.Name, series.ProductionYear);
        }

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in LocalItems(BaseItemKind.Episode, ourRoots))
        {
            if (item is not Episode episode || episode.ParentIndexNumber is null || episode.IndexNumber is null
                || !seriesKeys.TryGetValue(episode.SeriesId, out var sk))
            {
                continue;
            }

            keys.UnionWith(EpisodeKeys(sk, episode.ParentIndexNumber.Value, episode.IndexNumber.Value, episode.IndexNumberEnd, ProviderId(episode, "Tvdb"), ProviderId(episode, "Imdb")));
        }

        return keys;
    }

    /// <summary>Real (non-virtual) items of a kind, excluding anything inside Jellyshare's own folders.</summary>
    private IEnumerable<BaseItem> LocalItems(BaseItemKind kind, string[] excludeRoots)
    {
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = new[] { kind },
            Recursive = true,
            IsVirtualItem = false,
        };

        return _libraryManager.GetItemList(query)
            .Where(i => i.Path is null || !excludeRoots.Any(r => IsInside(i.Path, r)));
    }

    private static string? ProviderId(BaseItem item, string key) =>
        item.ProviderIds.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    // ---------------------------------------------------------------- identity keys

    /// <summary>
    /// Identity keys for a movie or show. Provider ids when known; title+year only as a fallback.
    /// </summary>
    private static List<string> TitleKeys(string? tmdb, string? imdb, string? tvdb, string? name, int? year)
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
    /// Keys for an episode: every show key × every episode number it covers, plus the episode's own ids.
    /// A double episode (E01-E02) claims both numbers, so neither half is imported separately.
    /// </summary>
    private static List<string> EpisodeKeys(List<string> seriesKeys, int season, int episode, int? episodeEnd, string? tvdb, string? imdb)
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

    // ---------------------------------------------------------------- files

    /// <summary>Skips virtual (missing) items and items that are themselves someone's .strm.</summary>
    private static bool IsPlayableRemote(RemoteItem item) =>
        !string.Equals(item.LocationType, "Virtual", StringComparison.OrdinalIgnoreCase)
        && !(item.Path is not null && item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase));

    private static string FriendFolder(FriendServer friend) => friend.Id.ToString("N");

    private static string TitleFolderName(string name, int? year, string? tmdb, string? tvdb, string? imdb)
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

    /// <summary>Creates the folder with its marker. Returns true if it was new.</summary>
    private static bool EnsureMarkedFolder(string dir, FriendServer friend)
    {
        var isNew = !Directory.Exists(dir);
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, MarkerFileName);
        if (!File.Exists(marker))
        {
            File.WriteAllText(marker, friend.Id.ToString("N") + "\n");
        }

        return isNew;
    }

    /// <summary>Writes the .strm only if its content changed. Returns true if it changed.</summary>
    private static bool WriteStrm(string strmPath, FriendServer friend, string remoteItemId, PluginConfiguration config, string streamBase)
    {
        var url = string.Format(
            CultureInfo.InvariantCulture,
            "{0}/Jellyshare/Stream/{1:N}/{2}?sig={3}",
            streamBase,
            friend.Id,
            Uri.EscapeDataString(remoteItemId),
            StreamSigner.Sign(config.SigningSecret, friend.Id, remoteItemId));

        if (File.Exists(strmPath) && File.ReadAllText(strmPath).Trim() == url)
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(strmPath)!);
        File.WriteAllText(strmPath, url);
        return true;
    }

    /// <summary>Deletes marked subfolders of <paramref name="parent"/> not in <paramref name="wanted"/>.</summary>
    private int RemoveMarkedFoldersExcept(string parent, HashSet<string> wanted)
    {
        if (!Directory.Exists(parent))
        {
            return 0;
        }

        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(parent))
        {
            if (wanted.Contains(Path.GetFileName(dir)) || !File.Exists(Path.Combine(dir, MarkerFileName)))
            {
                continue;
            }

            try
            {
                Directory.Delete(dir, recursive: true);
                removed++;
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Jellyshare: could not remove {Dir}", dir);
            }
        }

        return removed;
    }

    /// <summary>Deletes .strm files in a marked show folder that aren't wanted, then empty season folders.</summary>
    private int RemoveStrmFilesExcept(string showDir, HashSet<string> wantedRelative)
    {
        if (!File.Exists(Path.Combine(showDir, MarkerFileName)))
        {
            return 0;
        }

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(showDir, "*.strm", SearchOption.AllDirectories))
        {
            if (!wantedRelative.Contains(Path.GetRelativePath(showDir, file)))
            {
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Jellyshare: could not remove {File}", file);
                }
            }
        }

        foreach (var season in Directory.EnumerateDirectories(showDir))
        {
            TryDeleteIfEmpty(season);
        }

        return removed;
    }

    private static void TryDeleteIfEmpty(string dir)
    {
        try
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch (IOException)
        {
        }
    }

    private static string? FullPathOrNull(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

    private static bool IsInside(string path, string root)
    {
        var full = Path.GetFullPath(path);
        return full.Equals(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? string.Empty).Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim().TrimEnd('.');
        return cleaned.Length == 0 ? "Untitled" : cleaned;
    }

    private sealed class FriendCatalog
    {
        public List<RemoteItem> Movies { get; set; } = new();

        public List<RemoteItem> Series { get; set; } = new();

        public List<RemoteItem> Episodes { get; set; } = new();
    }

    private sealed class SyncResult
    {
        public int Kept { get; set; }

        public int Duplicates { get; set; }

        public bool Changed { get; set; }
    }
}

public class SyncSummary
{
    public bool Changed { get; set; }

    public List<string> Messages { get; } = new();
}
