using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Mirrors friends' movies into <see cref="PluginConfiguration.LibraryPath"/> as .strm files.
/// Priority: your own copy, then friends in list order. Each movie appears once.
/// </summary>
public class FriendSyncService
{
    /// <summary>Marker file in every folder Jellyshare creates. Only marked folders are ever deleted.</summary>
    public const string MarkerFileName = ".jellyshare";

    private readonly ILibraryManager _libraryManager;
    private readonly IServerApplicationHost _appHost;
    private readonly FriendClient _friendClient;
    private readonly ILogger<FriendSyncService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public FriendSyncService(ILibraryManager libraryManager, IServerApplicationHost appHost, FriendClient friendClient, ILogger<FriendSyncService> logger)
    {
        _libraryManager = libraryManager;
        _appHost = appHost;
        _friendClient = friendClient;
        _logger = logger;
    }

    public async Task<SyncSummary> SyncAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Jellyshare is not loaded.");
        var config = plugin.Configuration;
        var summary = new SyncSummary();

        if (string.IsNullOrWhiteSpace(config.LibraryPath))
        {
            summary.Messages.Add("Set the Jellyshare folder first.");
            return summary;
        }

        // Loopback, so Jellyfin reads friends' movies locally rather than out through Cloudflare and back.
        var streamBase = _appHost.GetLocalApiUrl("127.0.0.1", "http").TrimEnd('/');

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var root = Path.GetFullPath(config.LibraryPath);
            Directory.CreateDirectory(root);

            // Everything you own already "claims" its ids, so friends' copies of it are skipped.
            var claimed = GetLocalMovieKeys(root);

            var friends = config.Friends.Where(f => f.Enabled).ToList();
            var keepFriendFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < friends.Count; i++)
            {
                var friend = friends[i];
                var friendDir = Path.Combine(root, friend.Id.ToString("N"));
                keepFriendFolders.Add(friendDir);

                List<RemoteItem> movies;
                try
                {
                    movies = await _friendClient.GetMoviesAsync(friend, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Offline friend: leave their existing files alone rather than wiping them.
                    _logger.LogWarning(ex, "Jellyshare: could not reach {Friend}", friend.Name);
                    friend.LastSyncResult = "Could not reach server: " + ex.Message;
                    summary.Messages.Add($"{friend.Name}: could not reach server ({ex.Message})");
                    continue;
                }

                var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int added = 0, duplicates = 0;

                foreach (var movie in movies)
                {
                    // Skip items that are themselves someone's .strm (e.g. their own Jellyshare imports).
                    if (movie.Path is not null && movie.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var keys = KeysFor(movie.GetProviderId("Tmdb"), movie.GetProviderId("Imdb"), movie.Name, movie.ProductionYear);
                    if (keys.Any(claimed.Contains))
                    {
                        duplicates++;
                        continue;
                    }

                    claimed.UnionWith(keys);

                    var folderName = MovieFolderName(movie);
                    wanted.Add(folderName);
                    if (WriteStrm(Path.Combine(friendDir, folderName), movie, friend, config, streamBase))
                    {
                        added++;
                    }
                }

                var removed = RemoveUnwanted(friendDir, wanted);

                friend.LastSync = DateTime.UtcNow;
                friend.LastSyncResult = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} movies shared, {1} skipped because a higher-priority copy exists, {2} new, {3} removed.",
                    wanted.Count,
                    duplicates,
                    added,
                    removed);
                summary.Messages.Add($"{friend.Name}: {friend.LastSyncResult}");
                summary.Changed |= added > 0 || removed > 0;

                progress?.Report(100.0 * (i + 1) / Math.Max(1, friends.Count));
            }

            // Friends that were removed or disabled: delete their folders.
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (!keepFriendFolders.Contains(dir))
                {
                    summary.Changed |= RemoveUnwanted(dir, new HashSet<string>()) > 0;
                    TryDeleteIfEmpty(dir);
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

    private HashSet<string> GetLocalMovieKeys(string jellyshareRoot)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie },
            Recursive = true,
            IsVirtualItem = false,
        };

        foreach (var item in _libraryManager.GetItemList(query))
        {
            if (item.Path is not null && item.Path.StartsWith(jellyshareRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue; // our own imports don't count as "yours"
            }

            item.ProviderIds.TryGetValue("Tmdb", out var tmdb);
            item.ProviderIds.TryGetValue("Imdb", out var imdb);
            keys.UnionWith(KeysFor(tmdb, imdb, item.Name, item.ProductionYear));
        }

        return keys;
    }

    /// <summary>
    /// Identity keys for a movie. Provider ids when known; title+year only as a fallback.
    /// </summary>
    private static List<string> KeysFor(string? tmdb, string? imdb, string? name, int? year)
    {
        var keys = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(tmdb))
        {
            keys.Add("tmdb:" + tmdb.Trim());
        }

        if (!string.IsNullOrWhiteSpace(imdb))
        {
            keys.Add("imdb:" + imdb.Trim());
        }

        if (keys.Count == 0 && !string.IsNullOrWhiteSpace(name))
        {
            keys.Add("title:" + name.Trim().ToLowerInvariant() + "|" + year?.ToString(CultureInfo.InvariantCulture));
        }

        return keys;
    }

    private static string MovieFolderName(RemoteItem movie)
    {
        var sb = new StringBuilder(SafeName(movie.Name));
        if (movie.ProductionYear is int year)
        {
            sb.Append(CultureInfo.InvariantCulture, $" ({year})");
        }

        // Jellyfin reads these tags from folder names, so metadata matches the right movie.
        var tmdb = movie.GetProviderId("Tmdb");
        var imdb = movie.GetProviderId("Imdb");
        if (tmdb is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $" [tmdbid-{SafeName(tmdb)}]");
        }
        else if (imdb is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $" [imdbid-{SafeName(imdb)}]");
        }

        return sb.ToString();
    }

    /// <summary>Writes the .strm only if its content changed. Returns true for a new folder.</summary>
    private static bool WriteStrm(string movieDir, RemoteItem movie, FriendServer friend, PluginConfiguration config, string streamBase)
    {
        var isNew = !Directory.Exists(movieDir);
        Directory.CreateDirectory(movieDir);
        File.WriteAllText(Path.Combine(movieDir, MarkerFileName), friend.Id.ToString("N") + "\n" + movie.Id + "\n");

        var url = string.Format(
            CultureInfo.InvariantCulture,
            "{0}/Jellyshare/Stream/{1:N}/{2}?sig={3}",
            streamBase,
            friend.Id,
            Uri.EscapeDataString(movie.Id),
            StreamSigner.Sign(config.SigningSecret, friend.Id, movie.Id));

        var strmPath = Path.Combine(movieDir, Path.GetFileName(movieDir) + ".strm");
        if (!File.Exists(strmPath) || File.ReadAllText(strmPath).Trim() != url)
        {
            File.WriteAllText(strmPath, url);
        }

        return isNew;
    }

    private int RemoveUnwanted(string friendDir, HashSet<string> wanted)
    {
        if (!Directory.Exists(friendDir))
        {
            return 0;
        }

        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(friendDir))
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

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim().TrimEnd('.');
        return cleaned.Length == 0 ? "Untitled" : cleaned;
    }
}

public class SyncSummary
{
    public bool Changed { get; set; }

    public List<string> Messages { get; } = new();
}
