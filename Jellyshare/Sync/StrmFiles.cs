using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Writes and cleans up Jellyshare's .strm files. Only folders holding the marker file are ever
/// changed or deleted, so a wrongly chosen folder can't lose your own media.
/// </summary>
public class StrmFiles
{
    /// <summary>Marker file in every movie or show folder Jellyshare creates.</summary>
    public const string MarkerFileName = ".jellyshare";

    private readonly ILogger _logger;

    public StrmFiles(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Writes one friend's planned movies into their folder and removes the rest.
    /// Changed movie folders are added to <paramref name="changedFolders"/>.
    /// </summary>
    public void WriteMovies(string friendDir, Dictionary<string, string> wanted, Func<string, string> urlFor, ISet<string> changedFolders)
    {
        foreach (var (folderName, itemId) in wanted)
        {
            var movieDir = Path.Combine(friendDir, folderName);
            var changed = EnsureMarkedFolder(movieDir);
            changed |= WriteStrm(Path.Combine(movieDir, folderName + ".strm"), urlFor(itemId));
            if (changed)
            {
                changedFolders.Add(movieDir);
            }
        }

        foreach (var removed in RemoveMarkedFoldersExcept(friendDir, new HashSet<string>(wanted.Keys, StringComparer.OrdinalIgnoreCase)))
        {
            changedFolders.Add(removed);
        }
    }

    /// <summary>Deletes the movie folders of friends no longer in the list (or disabled).</summary>
    public void RemoveDepartedFriends(string movieRoot, IEnumerable<FriendServer> enabledFriends, ISet<string> changedFolders)
    {
        var keep = new HashSet<string>(enabledFriends.Select(f => f.Id.ToString("N")), StringComparer.OrdinalIgnoreCase);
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

    /// <summary>
    /// Writes the planned episodes and removes ones no longer wanted. Episodes whose friend
    /// <paramref name="keepFilesOf"/> says to keep (enabled but unreachable this sync) stay, so an
    /// offline friend's episodes don't vanish.
    /// </summary>
    public void WriteShows(string showRoot, ShowPlan plan, Func<FriendServer, string, string> urlFor, Func<Guid, bool> keepFilesOf, ISet<string> changedFolders)
    {
        foreach (var (showFolder, files) in plan.Shows)
        {
            var showDir = Path.Combine(showRoot, showFolder);
            var changed = EnsureMarkedFolder(showDir);
            foreach (var (relative, source) in files)
            {
                changed |= WriteStrm(Path.Combine(showDir, relative), urlFor(source.Friend, source.ItemId));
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
            if (RemoveUnwantedEpisodes(showDir, wanted, keepFilesOf) > 0)
            {
                changedFolders.Add(showDir);
            }
        }
    }

    private int RemoveUnwantedEpisodes(string showDir, Dictionary<string, EpisodeSource>? wanted, Func<Guid, bool> keepFilesOf)
    {
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(showDir, "*.strm", SearchOption.AllDirectories))
        {
            if (wanted is not null && wanted.ContainsKey(Path.GetRelativePath(showDir, file)))
            {
                continue;
            }

            if (DirectRouter.TryParseStreamPath(SafeReadAllText(file), out var owner, out _) && keepFilesOf(owner))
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

    /// <summary>Creates the folder with its marker. Returns true if it was new.</summary>
    public static bool EnsureMarkedFolder(string dir)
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
    public static bool WriteStrm(string strmPath, string url)
    {
        if (SafeReadAllText(strmPath)?.Trim() == url)
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(strmPath)!);
        File.WriteAllText(strmPath, url);
        return true;
    }

    /// <summary>Deletes marked subfolders of <paramref name="parent"/> not in <paramref name="wanted"/>. Returns the deleted paths.</summary>
    public List<string> RemoveMarkedFoldersExcept(string parent, HashSet<string> wanted)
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
}
