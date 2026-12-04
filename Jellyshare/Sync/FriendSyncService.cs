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
///
/// Layout:
///   Movies\{friend id}\Title (Year) [tmdbid-1]\Title (Year) [tmdbid-1].strm
///   Shows\Show (Year) [tvdbid-1]\Season 01\Show S01E01.strm
/// Show folders sit directly in the Shows folder (Jellyfin treats any top-level folder of a
/// Shows library as a show) and are shared by friends: each .strm's address names its friend.
/// </summary>
public class FriendSyncService
{
    /// <summary>Marker file in every movie or show folder Jellyshare creates. Only marked folders are ever touched.</summary>
    public const string MarkerFileName = ".jellyshare";

    /// <summary>Above this many changed folders, one full library scan beats many targeted refreshes.</summary>
    private const int TargetedRefreshLimit = 300;

    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly IServerApplicationHost _appHost;
    private readonly FriendClient _friendClient;
    private readonly NewMediaVisibility _visibility;
    private readonly ILogger<FriendSyncService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public FriendSyncService(
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        IServerApplicationHost appHost,
        FriendClient friendClient,
        NewMediaVisibility visibility,
        ILogger<FriendSyncService> logger)
    {
        _libraryManager = libraryManager;
        _libraryMonitor = libraryMonitor;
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

            var friends = config.Friends.Where(f => f.Enabled).ToList();

            // All friends at once: on a fast connection this is the slow part.
            var fetches = friends.Select(f => FetchFriendAsync(f, movieRoot is not null, showRoot is not null, cancellationToken)).ToList();

            // Meanwhile, work out what you own. Everything you own "claims" its keys.
            var claimedMovies = movieRoot is null ? new HashSet<string>() : GetLocalMovieKeys(ourRoots);
            var claimedEpisodes = showRoot is null ? new HashSet<string>() : GetLocalEpisodeKeys(ourRoots);

            var catalogs = await Task.WhenAll(fetches).ConfigureAwait(false);
            progress?.Report(50);

            var changedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var reachable = new HashSet<Guid>();
            var showPlan = new ShowPlan();

            // Apply priority strictly in list order.
            for (var i = 0; i < friends.Count; i++)
            {
                var friend = friends[i];
                var catalog = catalogs[i];
                if (catalog.Error is not null)
                {
                    // Offline friend: leave their existing files alone rather than wiping them.
                    friend.LastSyncResult = "Could not reach server: " + catalog.Error;
                    summary.Messages.Add($"{friend.Name}: could not reach server ({catalog.Error})");
                    continue;
                }

                reachable.Add(friend.Id);
                var parts = new List<string>();

                if (movieRoot is not null)
                {
                    var r = SyncMovies(Path.Combine(movieRoot, FriendFolder(friend)), catalog.Movies, claimedMovies, friend, config, streamBase, changedFolders);
                    parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} movies ({1} you or a higher friend already have)", r.Kept, r.Duplicates));
                }

                if (showRoot is not null)
                {
                    var r = PlanEpisodes(catalog, claimedEpisodes, friend, showPlan);
                    parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} episodes ({1} you or a higher friend already have)", r.Kept, r.Duplicates));
                }

                friend.LastSync = DateTime.UtcNow;
                friend.LastSyncResult = "Sharing " + string.Join(", ", parts) + ". "
                    + (DirectRouter.CanLinkDirectly(friend) ? "Apps stream directly from them." : "Video relays through this server.");
                summary.Messages.Add($"{friend.Name}: {friend.LastSyncResult}");
            }

            if (showRoot is not null)
            {
                WriteShows(showRoot, showPlan, reachable, config, streamBase, changedFolders);
            }

            if (movieRoot is not null)
            {
                RemoveDepartedFriends(movieRoot, friends, changedFolders);
            }

            progress?.Report(80);
            plugin.SaveConfiguration();

            summary.Changed = changedFolders.Count > 0;
            RefreshLibrary(changedFolders);

            // Items already in the library; new ones are handled as Jellyfin adds them.
            await _visibility.ApplyAllAsync(cancellationToken).ConfigureAwait(false);

            progress?.Report(100);
            return summary;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Everything that talks to one friend: direct-link check plus their catalog, in parallel.
    /// Never throws for network problems; they come back as <see cref="FriendCatalog.Error"/>.
    /// </summary>
    private async Task<FriendCatalog> FetchFriendAsync(FriendServer friend, bool movies, bool shows, CancellationToken cancellationToken)
    {
        var catalog = new FriendCatalog();
        try
        {
            var peer = EnsurePeerQuietlyAsync(friend, cancellationToken);
            var movieTask = movies ? _friendClient.GetItemsAsync(friend, "Movie", cancellationToken) : Task.FromResult(new List<RemoteItem>());
            var seriesTask = shows ? _friendClient.GetItemsAsync(friend, "Series", cancellationToken) : Task.FromResult(new List<RemoteItem>());
            var episodeTask = shows ? _friendClient.GetItemsAsync(friend, "Episode", cancellationToken) : Task.FromResult(new List<RemoteItem>());

            catalog.Movies = await movieTask.ConfigureAwait(false);
            catalog.Series = await seriesTask.ConfigureAwait(false);
            catalog.Episodes = await episodeTask.ConfigureAwait(false);
            await peer.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Jellyshare: could not reach {Friend}", friend.Name);
            catalog.Error = ex.Message;
        }

        return catalog;
    }

    /// <summary>Picks up a friend who installed Jellyshare since, or a revoked registration.</summary>
    private async Task EnsurePeerQuietlyAsync(FriendServer friend, CancellationToken cancellationToken)
    {
        try
        {
            await _friendClient.EnsurePeerAsync(friend, _appHost.SystemId, _appHost.FriendlyName, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogInformation(ex, "Jellyshare: direct-link check with {Friend} failed", friend.Name);
        }
    }

    /// <summary>
    /// Asks Jellyfin to rescan only the folders that changed, the way it reacts to files changing
    /// on disk. A big first import is cheaper as one full scan.
    /// </summary>
    private void RefreshLibrary(HashSet<string> changedFolders)
    {
        if (changedFolders.Count == 0)
        {
            return;
        }

        if (changedFolders.Count > TargetedRefreshLimit)
        {
            _libraryManager.QueueLibraryScan();
            return;
        }

        foreach (var folder in changedFolders)
        {
            _libraryMonitor.ReportFileSystemChanged(folder);
        }
    }

    // ---------------------------------------------------------------- movies

    private SyncResult SyncMovies(
        string friendDir,
        List<RemoteItem> movies,
        HashSet<string> claimed,
        FriendServer friend,
        PluginConfiguration config,
        string streamBase,
        HashSet<string> changedFolders)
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
            var changed = EnsureMarkedFolder(movieDir);
            changed |= WriteStrm(Path.Combine(movieDir, folderName + ".strm"), friend, movie.Id, config, streamBase);
            if (changed)
            {
                changedFolders.Add(movieDir);
            }

            result.Kept++;
        }

        foreach (var removed in RemoveMarkedFoldersExcept(friendDir, wanted))
        {
            changedFolders.Add(removed);
        }

        return result;
    }

    /// <summary>Movie folders of friends that were removed or disabled.</summary>
    private void RemoveDepartedFriends(string movieRoot, List<FriendServer> enabledFriends, HashSet<string> changedFolders)
    {
        var keep = new HashSet<string>(enabledFriends.Select(FriendFolder), StringComparer.OrdinalIgnoreCase);
        foreach (var dir in Directory.EnumerateDirectories(movieRoot))
        {
            if (keep.Contains(Path.GetFileName(dir)))
            {
                continue;
            }

            foreach (var removed in RemoveMarkedFoldersExcept(dir, new HashSet<string>()))
            {
                changedFolders.Add(removed);
            }

            TryDeleteIfEmpty(dir);
        }
    }

    // ---------------------------------------------------------------- shows

    /// <summary>Decides which of this friend's episodes are wanted. Writing happens once for all friends.</summary>
    private static SyncResult PlanEpisodes(FriendCatalog catalog, HashSet<string> claimed, FriendServer friend, ShowPlan plan)
    {
        var result = new SyncResult();
        var seriesById = new Dictionary<string, RemoteItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in catalog.Series)
        {
            seriesById.TryAdd(s.Id, s);
        }

        // Stable order: by show, season, episode, so the same copy wins each sync.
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

            var showFolder = plan.FolderFor(seriesKeys, () => TitleFolderName(series.Name, series.ProductionYear, series.GetProviderId("Tmdb"), series.GetProviderId("Tvdb"), series.GetProviderId("Imdb")));
            var relative = Path.Combine(SeasonFolderName(episode.ParentIndexNumber.Value), EpisodeFileName(series.Name, episode) + ".strm");
            if (!plan.TryAdd(showFolder, relative, friend, episode.Id))
            {
                continue; // same file name already planned (higher friend, or a duplicate on their server)
            }

            claimed.UnionWith(keys);
            result.Kept++;
        }

        return result;
    }

    /// <summary>
    /// Writes the planned episodes and removes ones no longer wanted. Files from friends who were
    /// unreachable this time are kept, so an offline friend's episodes don't vanish.
    /// </summary>
    private void WriteShows(string showRoot, ShowPlan plan, HashSet<Guid> reachable, PluginConfiguration config, string streamBase, HashSet<string> changedFolders)
    {
        foreach (var (showFolder, files) in plan.Shows)
        {
            var showDir = Path.Combine(showRoot, showFolder);
            var changed = EnsureMarkedFolder(showDir);
            foreach (var (relative, source) in files)
            {
                changed |= WriteStrm(Path.Combine(showDir, relative), source.Friend, source.ItemId, config, streamBase);
            }

            if (changed)
            {
                changedFolders.Add(showDir);
            }
        }

        foreach (var showDir in Directory.EnumerateDirectories(showRoot))
        {
            if (!File.Exists(Path.Combine(showDir, MarkerFileName)))
            {
                // Earlier layout (Shows\{friend id}\...): clear it out. Never touches unmarked folders.
                if (Guid.TryParseExact(Path.GetFileName(showDir), "N", out _))
                {
                    if (RemoveMarkedFoldersExcept(showDir, new HashSet<string>()).Count > 0)
                    {
                        changedFolders.Add(showDir);
                    }

                    TryDeleteIfEmpty(showDir);
                }

                continue;
            }

            plan.Shows.TryGetValue(Path.GetFileName(showDir), out var wanted);
            if (RemoveUnwantedEpisodes(showDir, wanted, reachable) > 0)
            {
                changedFolders.Add(showDir);
            }
        }
    }

    private int RemoveUnwantedEpisodes(string showDir, Dictionary<string, EpisodeSource>? wanted, HashSet<Guid> reachable)
    {
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(showDir, "*.strm", SearchOption.AllDirectories))
        {
            if (wanted is not null && wanted.ContainsKey(Path.GetRelativePath(showDir, file)))
            {
                continue;
            }

            // Keep files of friends we couldn't reach; drop removed friends' and unwanted ones.
            if (DirectRouter.TryParseStreamPath(SafeReadAllText(file), out var owner, out _) && !reachable.Contains(owner)
                && Plugin.Instance!.Configuration.Friends.Any(f => f.Id == owner && f.Enabled))
            {
                continue;
            }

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

        foreach (var season in Directory.EnumerateDirectories(showDir))
        {
            TryDeleteIfEmpty(season);
        }

        // Nothing left but the marker: remove the show.
        if (!Directory.EnumerateFiles(showDir, "*.strm", SearchOption.AllDirectories).Any())
        {
            try
            {
                Directory.Delete(showDir, recursive: true);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Jellyshare: could not remove {Dir}", showDir);
            }
        }

        return removed;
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
    private static bool EnsureMarkedFolder(string dir)
    {
        var marker = Path.Combine(dir, MarkerFileName);
        if (File.Exists(marker))
        {
            return false;
        }

        var isNew = !Directory.Exists(dir);
        Directory.CreateDirectory(dir);
        File.WriteAllText(marker, "Managed by Jellyshare. Files here are rewritten and deleted on sync.\n");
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

        if (SafeReadAllText(strmPath)?.Trim() == url)
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(strmPath)!);
        File.WriteAllText(strmPath, url);
        return true;
    }

    private static string? SafeReadAllText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Deletes marked subfolders of <paramref name="parent"/> not in <paramref name="wanted"/>. Returns the deleted paths.</summary>
    private List<string> RemoveMarkedFoldersExcept(string parent, HashSet<string> wanted)
    {
        var removed = new List<string>();
        if (!Directory.Exists(parent))
        {
            return removed;
        }

        foreach (var dir in Directory.EnumerateDirectories(parent))
        {
            if (wanted.Contains(Path.GetFileName(dir)) || !File.Exists(Path.Combine(dir, MarkerFileName)))
            {
                continue;
            }

            try
            {
                Directory.Delete(dir, recursive: true);
                removed.Add(dir);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Jellyshare: could not remove {Dir}", dir);
            }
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

    internal static bool IsInside(string path, string root)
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

        public string? Error { get; set; }
    }

    private sealed record EpisodeSource(FriendServer Friend, string ItemId);

    /// <summary>Show folder -> (path inside the show -> which friend's episode).</summary>
    private sealed class ShowPlan
    {
        public Dictionary<string, Dictionary<string, EpisodeSource>> Shows { get; } = new(StringComparer.OrdinalIgnoreCase);

        private Dictionary<string, string> FolderBySeriesKey { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// One folder per show, even when friends tag it differently (one has a TVDB id, another
        /// only TMDB): the first folder planned for any of its ids is reused.
        /// </summary>
        public string FolderFor(List<string> seriesKeys, Func<string> newName)
        {
            var folder = seriesKeys.Select(k => FolderBySeriesKey.GetValueOrDefault(k)).FirstOrDefault(f => f is not null) ?? newName();
            foreach (var key in seriesKeys)
            {
                FolderBySeriesKey.TryAdd(key, folder);
            }

            return folder;
        }

        public bool TryAdd(string showFolder, string relative, FriendServer friend, string itemId)
        {
            if (!Shows.TryGetValue(showFolder, out var files))
            {
                files = new Dictionary<string, EpisodeSource>(StringComparer.OrdinalIgnoreCase);
                Shows[showFolder] = files;
            }

            return files.TryAdd(relative, new EpisodeSource(friend, itemId));
        }
    }

    private sealed class SyncResult
    {
        public int Kept { get; set; }

        public int Duplicates { get; set; }
    }
}

public class SyncSummary
{
    public bool Changed { get; set; }

    public List<string> Messages { get; } = new();
}
