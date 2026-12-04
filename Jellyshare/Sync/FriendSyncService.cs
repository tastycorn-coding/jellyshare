using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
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
/// Fetching happens here; what to import is decided by <see cref="SyncPlanner"/>, and files are
/// written by <see cref="StrmFiles"/>.
///
/// Layout:
///   Movies\{friend id}\Title (Year) [tmdbid-1]\Title (Year) [tmdbid-1].strm
///   Shows\Show (Year) [tvdbid-1]\Season 01\Show S01E01.strm
/// Show folders sit directly in the Shows folder (Jellyfin treats any top-level folder of a
/// Shows library as a show) and are shared by friends: each .strm's address names its friend.
/// </summary>
public class FriendSyncService
{
    /// <summary>Above this many changed folders, one full library scan beats many targeted refreshes.</summary>
    private const int TargetedRefreshLimit = 300;

    /// <summary>Subtitle files fetched at the same time, across all friends.</summary>
    private const int SubtitleDownloadsAtOnce = 8;

    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly IServerApplicationHost _appHost;
    private readonly FriendClient _friendClient;
    private readonly NewMediaVisibility _visibility;
    private readonly OfflineFriends _offline;
    private readonly OneCopy _oneCopy;
    private readonly StrmFiles _files;
    private readonly SubtitleFiles _subtitles;
    private readonly ILogger<FriendSyncService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public FriendSyncService(
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        IServerApplicationHost appHost,
        FriendClient friendClient,
        NewMediaVisibility visibility,
        OfflineFriends offline,
        OneCopy oneCopy,
        ILogger<FriendSyncService> logger)
    {
        _libraryManager = libraryManager;
        _libraryMonitor = libraryMonitor;
        _appHost = appHost;
        _friendClient = friendClient;
        _visibility = visibility;
        _offline = offline;
        _oneCopy = oneCopy;
        _files = new StrmFiles(logger);
        _subtitles = new SubtitleFiles(logger);
        _logger = logger;
    }

    public async Task<SyncSummary> SyncAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Jellyshare is not loaded.");
        var summary = new SyncSummary();

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var config = plugin.Configuration;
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
            var secret = config.SigningSecret;
            var ourRoots = new[] { movieRoot, showRoot }.OfType<string>().ToArray();
            foreach (var root in ourRoots)
            {
                Directory.CreateDirectory(root);
            }

            // Snapshot: the list may be replaced while we work (friend added or removed).
            var friends = config.Friends.Where(f => f.Enabled).ToList();

            // All friends at once: on a fast connection this is the slow part.
            var fetches = friends.Select(f => FetchFriendAsync(f, movieRoot is not null, showRoot is not null, cancellationToken)).ToList();

            // Meanwhile, work out what you own. Everything you own "claims" its keys.
            var claimedMovies = movieRoot is null ? new HashSet<string>() : GetLocalMovieKeys(ourRoots);
            var claimedEpisodes = showRoot is null ? new HashSet<string>() : GetLocalEpisodeKeys(ourRoots);

            var catalogs = await Task.WhenAll(fetches).ConfigureAwait(false);
            progress?.Report(50);

            var changedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unreachable = new HashSet<Guid>();
            var showPlan = new ShowPlan();
            var moviePlans = new Dictionary<Guid, Dictionary<string, MovieSource>>();
            var counts = new Dictionary<Guid, Counts>();

            // Pass 1: direct friends, strictly in list order.
            for (var i = 0; i < friends.Count; i++)
            {
                var friend = friends[i];
                var catalog = catalogs[i];
                if (catalog.Error is not null)
                {
                    // Offline friend: leave their existing files alone rather than wiping them.
                    unreachable.Add(friend.Id);
                    continue;
                }

                var c = counts[friend.Id] = new Counts();
                moviePlans[friend.Id] = new Dictionary<string, MovieSource>(StringComparer.OrdinalIgnoreCase);
                if (movieRoot is not null)
                {
                    c.Movies = SyncPlanner.PlanMovies(catalog.Movies, claimedMovies, moviePlans[friend.Id], out c.Duplicates);
                }

                if (showRoot is not null)
                {
                    c.Episodes = SyncPlanner.PlanEpisodes(catalog.Series, catalog.Episodes, claimedEpisodes, friend, showPlan, out var d);
                    c.Duplicates += d;
                }
            }

            // Pass 2: what friends pass on from their friends, after every direct friend.
            for (var i = 0; i < friends.Count; i++)
            {
                var friend = friends[i];
                var catalog = catalogs[i];
                if (catalog.Error is not null || catalog.Reshared is not { } re)
                {
                    continue;
                }

                var c = counts[friend.Id];
                if (movieRoot is not null)
                {
                    c.ViaMovies = SyncPlanner.PlanMovies(re.Movies, claimedMovies, moviePlans[friend.Id], out var d, viaFriend: true);
                    c.Duplicates += d;
                }

                if (showRoot is not null)
                {
                    c.ViaEpisodes = SyncPlanner.PlanEpisodes(re.Series, re.Episodes, claimedEpisodes, friend, showPlan, out var d, viaFriend: true);
                    c.Duplicates += d;
                }
            }

            if (movieRoot is not null)
            {
                foreach (var friend in friends.Where(f => !unreachable.Contains(f.Id)))
                {
                    _files.WriteMovies(
                        Path.Combine(movieRoot, friend.Id.ToString("N")),
                        moviePlans[friend.Id],
                        s => SyncPlanner.StrmUrl(streamBase, friend, s.ItemId, secret, s.ViaFriend),
                        changedFolders);
                }

                _files.RemoveDepartedFriends(movieRoot, friends, changedFolders);
            }

            if (showRoot is not null)
            {
                _files.WriteShows(
                    showRoot,
                    showPlan,
                    s => SyncPlanner.StrmUrl(streamBase, s.Friend, s.ItemId, secret, s.ViaFriend),
                    owner => unreachable.Contains(owner),
                    changedFolders);
            }

            var subtitleWork = PlanSubtitles(movieRoot, showRoot, friends, unreachable, moviePlans, showPlan, changedFolders);
            var subtitleResult = await DownloadSubtitlesAsync(subtitleWork, friends, changedFolders, cancellationToken).ConfigureAwait(false);

            var results = new Dictionary<Guid, string>();
            for (var i = 0; i < friends.Count; i++)
            {
                var friend = friends[i];
                results[friend.Id] = catalogs[i].Error is { } error
                    ? "Could not reach server: " + error
                    : counts[friend.Id].Describe(movieRoot is not null, showRoot is not null, catalogs[i].Reshared is not null, friend);
                summary.Messages.Add($"{friend.Name}: {results[friend.Id]}");
            }

            if (subtitleResult is not null)
            {
                summary.Messages.Add(subtitleResult);
            }

            progress?.Report(80);

            var now = DateTime.UtcNow;
            plugin.Mutate(_ =>
            {
                for (var i = 0; i < friends.Count; i++)
                {
                    var friend = friends[i];
                    friend.LastSyncResult = results.GetValueOrDefault(friend.Id, friend.LastSyncResult);
                    if (!unreachable.Contains(friend.Id))
                    {
                        friend.LastSync = now;
                        friend.OffersFriendsOfFriends = catalogs[i].Reshared is not null;
                    }
                }
            });

            summary.Changed = changedFolders.Count > 0;

            // A show you partly own and friends' episodes of it must be one show, not two.
            var mergingTurnedOn = showRoot is not null && _oneCopy.EnsureSeriesMerging(showRoot);
            if (mergingTurnedOn)
            {
                summary.Messages.Add("Turned on \"merge series spread across folders\" for your Shows library, so each show appears once.");
                _libraryManager.QueueLibraryScan(); // existing shows only merge once rescanned
            }
            else
            {
                RefreshLibrary(changedFolders);
            }

            // Items already in the library; new ones are handled as Jellyfin adds them.
            await _visibility.ApplyAllAsync(cancellationToken).ConfigureAwait(false);

            // A sync that reached a friend marked offline means they're back; new items of offline
            // friends get hidden; and a changed "hide offline friends" setting takes effect.
            for (var i = 0; i < friends.Count; i++)
            {
                if (catalogs[i].Error is null)
                {
                    _offline.Report(friends[i].Id, reachable: true, now);
                }
            }

            await _offline.ApplyAllAsync(cancellationToken).ConfigureAwait(false);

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

            var reshared = FetchResharedAsync(friend, movies, shows, cancellationToken);

            catalog.Movies = await movieTask.ConfigureAwait(false);
            catalog.Series = await seriesTask.ConfigureAwait(false);
            catalog.Episodes = await episodeTask.ConfigureAwait(false);
            catalog.Reshared = await reshared.ConfigureAwait(false);
            await peer.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Jellyshare: could not reach {Friend}", friend.Name);
            catalog.Error = ex.Message;
        }

        return catalog;
    }

    /// <summary>
    /// What this friend passes on from their own friends, or null if they don't offer it to us
    /// (or we turned it off). Problems here never fail the friend's sync.
    /// </summary>
    private async Task<FriendCatalog?> FetchResharedAsync(FriendServer friend, bool movies, bool shows, CancellationToken cancellationToken)
    {
        if (!friend.IncludeFriendsOfFriends)
        {
            return null;
        }

        try
        {
            var none = Task.FromResult<List<RemoteItem>?>(new List<RemoteItem>());
            var movieTask = movies ? _friendClient.GetResharedItemsAsync(friend, "Movie", cancellationToken) : none;
            var seriesTask = shows ? _friendClient.GetResharedItemsAsync(friend, "Series", cancellationToken) : none;
            var episodeTask = shows ? _friendClient.GetResharedItemsAsync(friend, "Episode", cancellationToken) : none;

            var m = await movieTask.ConfigureAwait(false);
            var s = await seriesTask.ConfigureAwait(false);
            var e = await episodeTask.ConfigureAwait(false);
            if (m is null || s is null || e is null)
            {
                return null;
            }

            return new FriendCatalog { Movies = m, Series = s, Episodes = e };
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            _logger.LogInformation(ex, "Jellyshare: friends-of-friends list from {Friend} failed", friend.Name);
            return null;
        }
    }

    /// <summary>Picks up a friend who installed Jellyshare since, or a revoked registration.</summary>
    private async Task EnsurePeerQuietlyAsync(FriendServer friend, CancellationToken cancellationToken)
    {
        try
        {
            // Check on a copy, then store under the config lock.
            var probe = new FriendServer
            {
                Id = friend.Id,
                Url = friend.Url,
                AccessToken = friend.AccessToken,
                CfAccessClientId = friend.CfAccessClientId,
                CfAccessClientSecret = friend.CfAccessClientSecret,
                PeerId = friend.PeerId,
                PeerSecret = friend.PeerSecret,
            };
            await _friendClient.EnsurePeerAsync(probe, _appHost.SystemId, _appHost.FriendlyName, cancellationToken).ConfigureAwait(false);

            if (probe.PeerId != friend.PeerId || probe.PeerSecret != friend.PeerSecret || probe.AllowsReshare != friend.AllowsReshare)
            {
                Plugin.Instance!.Mutate(_ =>
                {
                    friend.PeerId = probe.PeerId;
                    friend.PeerSecret = probe.PeerSecret;
                    friend.AllowsReshare = probe.AllowsReshare;
                });
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogInformation(ex, "Jellyshare: direct-link check with {Friend} failed", friend.Name);
        }
    }

    /// <summary>
    /// Works out which friends' subtitle files each Jellyshare folder should hold, removes the ones
    /// no longer wanted, and returns the ones to fetch.
    /// </summary>
    private List<SubtitleDownload> PlanSubtitles(
        string? movieRoot,
        string? showRoot,
        List<FriendServer> friends,
        HashSet<Guid> unreachable,
        Dictionary<Guid, Dictionary<string, MovieSource>> moviePlans,
        ShowPlan showPlan,
        HashSet<string> changedFolders)
    {
        var work = new List<SubtitleDownload>();
        if (movieRoot is not null)
        {
            foreach (var friend in friends.Where(f => !unreachable.Contains(f.Id)))
            {
                foreach (var (folderName, source) in moviePlans[friend.Id])
                {
                    var wanted = new Dictionary<string, SubtitleSource>(StringComparer.OrdinalIgnoreCase);
                    SubtitleFiles.AddWanted(wanted, folderName + ".strm", friend, source.ItemId, source.ViaFriend, source.Subtitles);
                    work.AddRange(_subtitles.Reconcile(Path.Combine(movieRoot, friend.Id.ToString("N"), folderName), wanted, _ => false, changedFolders));
                }
            }
        }

        if (showRoot is not null)
        {
            foreach (var showDir in Directory.EnumerateDirectories(showRoot))
            {
                if (!File.Exists(Path.Combine(showDir, StrmFiles.MarkerFileName)))
                {
                    continue;
                }

                var wanted = new Dictionary<string, SubtitleSource>(StringComparer.OrdinalIgnoreCase);
                if (showPlan.Shows.TryGetValue(Path.GetFileName(showDir), out var files))
                {
                    foreach (var (relative, source) in files)
                    {
                        SubtitleFiles.AddWanted(wanted, relative, source.Friend, source.ItemId, source.ViaFriend, source.Subtitles);
                    }
                }

                work.AddRange(_subtitles.Reconcile(showDir, wanted, unreachable.Contains, changedFolders));
            }
        }

        return work;
    }

    /// <summary>
    /// Fetches subtitle files a few at a time. One that fails is tried again next sync.
    /// Returns a line for the sync result, or null if there was nothing to fetch.
    /// </summary>
    private async Task<string?> DownloadSubtitlesAsync(List<SubtitleDownload> work, List<FriendServer> friends, HashSet<string> changedFolders, CancellationToken cancellationToken)
    {
        if (work.Count == 0)
        {
            return null;
        }

        var byId = friends.ToDictionary(f => f.Id);
        var written = new System.Collections.Concurrent.ConcurrentBag<SubtitleDownload>();
        var failed = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = SubtitleDownloadsAtOnce, CancellationToken = cancellationToken };

        // Record what was written even if the sync is cancelled part way, or those files would
        // look like someone else's and never be cleaned up.
        try
        {
            await Parallel.ForEachAsync(work, options, async (download, ct) =>
            {
                var source = download.Source;
                try
                {
                    var content = await _friendClient.DownloadSubtitleAsync(
                        byId[source.FriendId],
                        source.ItemId,
                        source.Stream.Index,
                        RemoteStream.SidecarExtension(source.Stream.Codec)!,
                        source.ViaFriend,
                        ct).ConfigureAwait(false);
                    SubtitleFiles.Write(download, content);
                    written.Add(download);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                    || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    _logger.LogInformation(ex, "Jellyshare: could not fetch subtitle {File}", download.RelativePath);
                    Interlocked.Increment(ref failed);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _subtitles.Record(written);
        }

        foreach (var download in written)
        {
            changedFolders.Add(download.Folder);
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "Subtitles: {0} new files{1}.",
            written.Count,
            failed > 0 ? string.Format(CultureInfo.InvariantCulture, ", {0} could not be fetched and will be tried again next sync", failed) : string.Empty);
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

    // ---------------------------------------------------------------- what you own

    private HashSet<string> GetLocalMovieKeys(string[] ourRoots)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in LocalItems(BaseItemKind.Movie, ourRoots))
        {
            keys.UnionWith(SyncPlanner.TitleKeys(ProviderId(item, "Tmdb"), ProviderId(item, "Imdb"), null, item.Name, item.ProductionYear));
        }

        return keys;
    }

    private HashSet<string> GetLocalEpisodeKeys(string[] ourRoots)
    {
        var seriesKeys = new Dictionary<Guid, List<string>>();
        foreach (var series in LocalItems(BaseItemKind.Series, Array.Empty<string>()))
        {
            seriesKeys[series.Id] = SyncPlanner.TitleKeys(ProviderId(series, "Tmdb"), ProviderId(series, "Imdb"), ProviderId(series, "Tvdb"), series.Name, series.ProductionYear);
        }

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in LocalItems(BaseItemKind.Episode, ourRoots))
        {
            if (item is not Episode episode || episode.ParentIndexNumber is null || episode.IndexNumber is null
                || !seriesKeys.TryGetValue(episode.SeriesId, out var sk))
            {
                continue;
            }

            keys.UnionWith(SyncPlanner.EpisodeKeys(sk, episode.ParentIndexNumber.Value, episode.IndexNumber.Value, episode.IndexNumberEnd, ProviderId(episode, "Tvdb"), ProviderId(episode, "Imdb")));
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

    private static string? FullPathOrNull(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

    internal static bool IsInside(string path, string root)
    {
        var full = Path.GetFullPath(path);
        return full.Equals(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FriendCatalog
    {
        public List<RemoteItem> Movies { get; set; } = new();

        public List<RemoteItem> Series { get; set; } = new();

        public List<RemoteItem> Episodes { get; set; } = new();

        /// <summary>Gets or sets what they pass on from their friends; null if not offered.</summary>
        public FriendCatalog? Reshared { get; set; }

        public string? Error { get; set; }
    }

    private sealed class Counts
    {
        public int Movies;
        public int Episodes;
        public int ViaMovies;
        public int ViaEpisodes;
        public int Duplicates;

        public string Describe(bool movies, bool shows, bool offersFriendsOfFriends, FriendServer friend)
        {
            var parts = new List<string>();
            if (movies)
            {
                parts.Add(Movies + " movies");
            }

            if (shows)
            {
                parts.Add(Episodes + " episodes");
            }

            var text = "Sharing " + string.Join(", ", parts);
            if (offersFriendsOfFriends)
            {
                text += string.Format(CultureInfo.InvariantCulture, ", plus {0} movies and {1} episodes from their friends", ViaMovies, ViaEpisodes);
            }

            return text + string.Format(CultureInfo.InvariantCulture, " ({0} skipped: you or a higher friend already have them). ", Duplicates)
                + (DirectRouter.CanLinkDirectly(friend) ? "Apps stream directly from them." : "Video relays through this server.");
        }
    }
}

public class SyncSummary
{
    public bool Changed { get; set; }

    public List<string> Messages { get; } = new();
}
