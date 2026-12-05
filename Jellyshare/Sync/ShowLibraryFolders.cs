using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// A Shows library treats every folder directly inside one of its folders as a show, so the
/// friend folders (Shows\Alice\Show\Season 01) must each be a folder of the library themselves,
/// rather than the Jellyshare Shows folder above them. This keeps that so as friends come, go and
/// are renamed.
/// </summary>
public class ShowLibraryFolders
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger _logger;

    public ShowLibraryFolders(ILibraryManager libraryManager, ILogger logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>
    /// Points the Shows library at <paramref name="friendDirs"/>. Returns a line for the sync
    /// result when something needs your attention, else null; <paramref name="changed"/> says
    /// whether any library changed (it then needs a scan).
    /// </summary>
    public string? Ensure(string showRoot, IReadOnlyCollection<string> friendDirs, out bool changed)
    {
        changed = false;
        var libraries = _libraryManager.GetVirtualFolders();

        // The libraries already holding the Jellyshare Shows folder or any folder in it.
        var targets = libraries.Where(l => (l.Locations ?? Array.Empty<string>()).Any(loc => IsSameOrInside(loc, showRoot))).ToList();
        if (targets.Count == 0)
        {
            // The one "Set up folders" chose, else your only Shows library.
            var chosen = Plugin.Instance?.Configuration.ShowsLibraryName;
            var shows = libraries.Where(l => !string.IsNullOrEmpty(chosen) && string.Equals(l.Name, chosen, StringComparison.OrdinalIgnoreCase)).ToList();
            if (shows.Count == 0)
            {
                shows = libraries.Where(l => l.CollectionType == CollectionTypeOptions.tvshows).ToList();
            }

            if (shows.Count != 1)
            {
                return friendDirs.Count == 0
                    ? null
                    : $"Add each friend's folder in {showRoot} to your Shows library (Dashboard > Libraries), so their shows appear.";
            }

            targets = shows;
        }

        var wanted = new HashSet<string>(friendDirs.Select(Full), StringComparer.OrdinalIgnoreCase);
        foreach (var library in targets)
        {
            var locations = (library.Locations ?? Array.Empty<string>()).Select(Full).ToList();
            try
            {
                foreach (var dir in wanted.Where(d => !locations.Contains(d, StringComparer.OrdinalIgnoreCase)))
                {
                    _libraryManager.AddMediaPath(library.Name, new MediaPathInfo(dir));
                    _logger.LogInformation("Jellyshare: added {Folder} to {Library}", dir, library.Name);
                    changed = true;
                }

                // The Shows folder itself, and friends no longer there.
                foreach (var location in locations.Where(l => IsSameOrInside(l, showRoot) && !wanted.Contains(l)))
                {
                    _libraryManager.RemoveMediaPath(library.Name, location);
                    _logger.LogInformation("Jellyshare: removed {Folder} from {Library}", location, library.Name);
                    changed = true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Jellyshare: could not update the folders of {Library}", library.Name);
                return $"Could not update the folders of your \"{library.Name}\" library: {ex.Message}";
            }
        }

        return null;
    }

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
