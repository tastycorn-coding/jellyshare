using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// The "Set up folders" button: makes Jellyshare\Movies and Jellyshare\Shows in Jellyfin's own
/// data folder, puts them in the settings, and adds them to your movies and shows libraries
/// (found by type, whatever they're called; made if you have none). Folders Jellyshare used before
/// are taken out of the libraries and its files in them removed.
/// </summary>
public class LibrarySetup
{
    private readonly ILibraryManager _libraryManager;
    private readonly IServerApplicationPaths _paths;
    private readonly ILogger<LibrarySetup> _logger;

    public LibrarySetup(ILibraryManager libraryManager, IServerApplicationPaths paths, ILogger<LibrarySetup> logger)
    {
        _libraryManager = libraryManager;
        _paths = paths;
        _logger = logger;
    }

    public async Task<List<string>> RunAsync()
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Jellyshare is not loaded.");
        var messages = new List<string>();
        var root = Path.Combine(_paths.ProgramDataPath, "Jellyshare");
        var movies = Path.Combine(root, "Movies");
        var shows = Path.Combine(root, "Shows");
        Directory.CreateDirectory(movies);
        Directory.CreateDirectory(shows);

        var oldMovies = FullOrNull(plugin.Configuration.LibraryPath);
        var oldShows = FullOrNull(plugin.Configuration.ShowsLibraryPath);

        var movieLibrary = await PickOrCreateAsync(CollectionTypeOptions.movies, "Movies", oldMovies, messages).ConfigureAwait(false);
        var showLibrary = await PickOrCreateAsync(CollectionTypeOptions.tvshows, "Shows", oldShows, messages).ConfigureAwait(false);

        // Out with the old folders first, so nothing shows twice.
        RetireOldFolder(oldMovies, movies, messages);
        RetireOldFolder(oldShows, shows, messages);

        if (!Locations(movieLibrary).Contains(Full(movies), StringComparer.OrdinalIgnoreCase))
        {
            _libraryManager.AddMediaPath(movieLibrary, new MediaPathInfo(movies));
        }

        messages.Insert(0, $"Movies: {movies}, in your \"{movieLibrary}\" library.");
        messages.Insert(1, $"Shows: {shows}. Each friend's folder in it goes into your \"{showLibrary}\" library as they sync.");

        plugin.Mutate(c =>
        {
            c.LibraryPath = movies;
            c.ShowsLibraryPath = shows;
            c.ShowsLibraryName = showLibrary;
        });

        _libraryManager.QueueLibraryScan();
        return messages;
    }

    /// <summary>
    /// The library of this type to use: the one holding the old Jellyshare folder, else the first
    /// by name, else a new one.
    /// </summary>
    private async Task<string> PickOrCreateAsync(CollectionTypeOptions type, string newName, string? oldFolder, List<string> messages)
    {
        var ofType = _libraryManager.GetVirtualFolders().Where(l => l.CollectionType == type).OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var holding = oldFolder is null ? null : ofType.FirstOrDefault(l => (l.Locations ?? Array.Empty<string>()).Any(loc => IsSameOrInside(loc, oldFolder)));
        var pick = holding ?? ofType.FirstOrDefault();
        if (pick is not null)
        {
            if (holding is null && ofType.Count > 1)
            {
                messages.Add($"You have {ofType.Count} {newName.ToLowerInvariant()} libraries; used \"{pick.Name}\".");
            }

            return pick.Name;
        }

        var name = newName;
        for (var n = 2; _libraryManager.GetVirtualFolders().Any(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)); n++)
        {
            name = newName + " " + n;
        }

        await _libraryManager.AddVirtualFolder(name, type, new LibraryOptions(), false).ConfigureAwait(false);
        messages.Add($"Made a \"{name}\" library, since you had none.");
        return name;
    }

    /// <summary>Takes an earlier Jellyshare folder out of every library and removes Jellyshare's files in it.</summary>
    private void RetireOldFolder(string? old, string replacement, List<string> messages)
    {
        if (old is null || IsSameOrInside(replacement, old) || IsSameOrInside(old, replacement))
        {
            return;
        }

        foreach (var library in _libraryManager.GetVirtualFolders())
        {
            foreach (var location in Locations(library.Name).Where(l => IsSameOrInside(l, old)))
            {
                _libraryManager.RemoveMediaPath(library.Name, location);
                _logger.LogInformation("Jellyshare: removed old folder {Folder} from {Library}", location, library.Name);
            }
        }

        if (!Directory.Exists(old))
        {
            return;
        }

        try
        {
            var files = new StrmFiles(_logger);
            files.RemoveOldMarkedFolders(old);
            new FriendFolders(files, _logger).RemoveOthers(old, Array.Empty<string>(), new HashSet<string>());
            new SubtitleFiles(_logger).RemoveDownloaded(old, new HashSet<string>());
            if (!Directory.EnumerateFileSystemEntries(old).Any())
            {
                Directory.Delete(old);
                messages.Add($"Removed the old folder {old}.");
            }
            else
            {
                messages.Add($"Took {old} out of your libraries; it still holds files that aren't Jellyshare's, so it was left.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Jellyshare: could not clear the old folder {Folder}", old);
            messages.Add($"Took {old} out of your libraries, but could not delete it: {ex.Message}");
        }
    }

    private IEnumerable<string> Locations(string libraryName) =>
        (_libraryManager.GetVirtualFolders().FirstOrDefault(l => l.Name == libraryName)?.Locations ?? Array.Empty<string>()).Select(Full);

    private static string? FullOrNull(string? path) => string.IsNullOrWhiteSpace(path) ? null : Full(path.Trim());

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsSameOrInside(string path, string root)
    {
        try
        {
            return FriendSyncService.IsInside(path, Full(root));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
