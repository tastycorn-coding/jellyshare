using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Writes and cleans up Jellyshare's .strm files inside a friend's folder
/// (<see cref="FriendFolders"/>): one .strm per movie or episode and nothing else.
///
/// A folder is only ever deleted if it holds no video file of its own (only .strm files and what
/// Jellyfin saves beside them), so media you put in a friend's folder by mistake is never lost.
/// </summary>
public class StrmFiles
{
    /// <summary>Marker earlier versions put in every movie and show folder; removed as folders are rewritten.</summary>
    public const string MarkerFileName = ".jellyshare";

    /// <summary>Real video files: a folder holding one is never deleted.</summary>
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".mts", ".iso", ".mpg", ".mpeg",
        ".webm", ".flv", ".vob", ".divx", ".ogv", ".3gp", ".rmvb", ".img",
    };

    private readonly ILogger _logger;

    public StrmFiles(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Writes one friend's planned movies into their folder and removes the rest.
    /// Changed movie folders are added to <paramref name="changedFolders"/>.
    /// </summary>
    public void WriteMovies(string friendDir, Dictionary<string, MovieSource> wanted, Func<MovieSource, string> urlFor, ISet<string> changedFolders)
    {
        foreach (var (folderName, source) in wanted)
        {
            var movieDir = Path.Combine(friendDir, folderName);
            var changed = TryWrite(movieDir, () => EnsureFolder(movieDir));
            changed |= TryWrite(movieDir, () => WriteStrm(Path.Combine(movieDir, folderName + ".strm"), urlFor(source)));
            if (changed)
            {
                changedFolders.Add(movieDir);
            }
        }

        foreach (var removed in RemoveFoldersExcept(friendDir, new HashSet<string>(wanted.Keys, StringComparer.OrdinalIgnoreCase)))
        {
            changedFolders.Add(removed);
        }
    }

    /// <summary>
    /// Writes one friend's planned shows into their folder and removes episodes and shows no
    /// longer wanted.
    /// </summary>
    public void WriteShows(string friendDir, ShowPlan plan, Func<EpisodeSource, string> urlFor, ISet<string> changedFolders)
    {
        foreach (var (showFolder, files) in plan.Shows)
        {
            var showDir = Path.Combine(friendDir, showFolder);
            var changed = TryWrite(showDir, () => EnsureFolder(showDir));
            foreach (var (relative, source) in files)
            {
                var file = Path.Combine(showDir, relative);
                changed |= TryWrite(file, () => WriteStrm(file, urlFor(source)));
            }

            if (changed)
            {
                changedFolders.Add(showDir);
            }
        }

        foreach (var showDir in Directory.EnumerateDirectories(friendDir))
        {
            plan.Shows.TryGetValue(Path.GetFileName(showDir), out var wanted);
            if (RemoveUnwantedEpisodes(showDir, wanted) > 0)
            {
                changedFolders.Add(showDir);
            }
        }
    }

    private int RemoveUnwantedEpisodes(string showDir, Dictionary<string, EpisodeSource>? wanted)
    {
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(showDir, "*.strm", SearchOption.AllDirectories))
        {
            if (wanted is not null && wanted.ContainsKey(Path.GetRelativePath(showDir, file)))
            {
                continue;
            }

            try
            {
                File.Delete(file);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Jellyshare: could not remove {File}", file);
            }
        }

        foreach (var season in Directory.EnumerateDirectories(showDir))
        {
            if (!HasStrmOrVideo(season))
            {
                TryDelete(season);
            }
        }

        if (!HasStrmOrVideo(showDir))
        {
            TryDelete(showDir);
        }

        return removed;
    }

    /// <summary>
    /// One file the disk refuses (a name it doesn't allow, a file in use) is skipped, so it can't
    /// stop everything after it from syncing.
    /// </summary>
    private bool TryWrite(string path, Func<bool> write)
    {
        try
        {
            return write();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Jellyshare: could not write {Path}", path);
            return false;
        }
    }

    /// <summary>Creates the folder; drops an earlier version's marker. Returns true if it was new.</summary>
    public static bool EnsureFolder(string dir)
    {
        var isNew = !Directory.Exists(dir);
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, MarkerFileName);
        if (!isNew && File.Exists(marker))
        {
            File.Delete(marker);
        }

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

    /// <summary>
    /// Deletes subfolders of a friend's folder not in <paramref name="wanted"/>, except any holding
    /// a video file of its own. Returns the deleted paths.
    /// </summary>
    public List<string> RemoveFoldersExcept(string friendDir, HashSet<string> wanted)
    {
        var removed = new List<string>();
        if (!Directory.Exists(friendDir))
        {
            return removed;
        }

        foreach (var dir in Directory.EnumerateDirectories(friendDir))
        {
            if (wanted.Contains(Path.GetFileName(dir)) || HoldsVideo(dir))
            {
                continue;
            }

            if (TryDelete(dir))
            {
                removed.Add(dir);
            }
        }

        return removed;
    }

    /// <summary>
    /// Earlier versions' folders directly under <paramref name="parent"/>, known by their marker
    /// (shows used to sit right in the Shows folder). Returns the deleted paths.
    /// </summary>
    public List<string> RemoveOldMarkedFolders(string parent)
    {
        var removed = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(parent))
        {
            if (File.Exists(Path.Combine(dir, MarkerFileName)) && !HoldsVideo(dir) && TryDelete(dir))
            {
                removed.Add(dir);
            }
        }

        return removed;
    }

    private static bool HoldsVideo(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any(f => VideoExtensions.Contains(Path.GetExtension(f)));

    private static bool HasStrmOrVideo(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Any(f => Path.GetExtension(f).Equals(".strm", StringComparison.OrdinalIgnoreCase) || VideoExtensions.Contains(Path.GetExtension(f)));

    private bool TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Jellyshare: could not remove {Dir}", dir);
            return false;
        }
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
}
