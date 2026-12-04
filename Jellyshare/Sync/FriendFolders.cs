using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// One folder per friend inside each Jellyshare folder, named after them ("Alice"). A hidden file
/// in it records whose it is, so renaming a friend renames their folder, and two friends with the
/// same name get "Alice" and "Alice (2)". Folders you made yourself are never used or touched.
/// </summary>
public class FriendFolders
{
    /// <summary>Hidden file in each friend folder holding the friend's id.</summary>
    public const string MarkerFileName = ".jellyshare-friend";

    private const int MaxNameLength = 60;

    private readonly StrmFiles _files;
    private readonly ILogger _logger;

    public FriendFolders(StrmFiles files, ILogger logger)
    {
        _files = files;
        _logger = logger;
    }

    /// <summary>
    /// Folder names for these friends, in list order: their name, numbered when taken by an earlier
    /// friend or by a folder that isn't a friend's.
    /// </summary>
    public static Dictionary<Guid, string> FolderNames(IEnumerable<FriendServer> friends, IEnumerable<string> reserved)
    {
        var used = new HashSet<string>(reserved, StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<Guid, string>();
        foreach (var friend in friends)
        {
            var name = SyncPlanner.SafeName(friend.Name);
            name = name.Length > MaxNameLength ? name[..MaxNameLength].TrimEnd(' ', '.') : name;
            var candidate = name;
            for (var n = 2; !used.Add(candidate); n++)
            {
                candidate = string.Format(CultureInfo.InvariantCulture, "{0} ({1})", name, n);
            }

            names[friend.Id] = candidate;
        }

        return names;
    }

    /// <summary>Whose a folder is: its marker, or an earlier version's folder named by friend id.</summary>
    public static bool TryGetOwner(string dir, out Guid friendId)
    {
        if (Guid.TryParseExact(Path.GetFileName(dir), "N", out friendId))
        {
            return true;
        }

        try
        {
            var marker = Path.Combine(dir, MarkerFileName);
            return File.Exists(marker) && Guid.TryParse(File.ReadAllText(marker).Trim(), out friendId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            friendId = Guid.Empty;
            return false;
        }
    }

    /// <summary>
    /// Gives each friend their folder under <paramref name="root"/>: renames existing ones (earlier
    /// layout, or the friend was renamed) and creates missing ones. Returns friend id -> full path;
    /// <paramref name="moved"/> says whether any folder was renamed.
    /// </summary>
    public Dictionary<Guid, string> Arrange(string root, IReadOnlyList<FriendServer> friends, out bool moved)
    {
        moved = false;
        var owned = new Dictionary<Guid, string>();
        var reserved = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (TryGetOwner(dir, out var owner))
            {
                owned.TryAdd(owner, dir);
            }
            else
            {
                reserved.Add(Path.GetFileName(dir)); // yours: never taken over
            }
        }

        var names = FolderNames(friends, reserved);
        var paths = new Dictionary<Guid, string>();

        // First out of the way, so two friends can swap names.
        foreach (var friend in friends)
        {
            var target = Path.Combine(root, names[friend.Id]);
            if (owned.TryGetValue(friend.Id, out var current) && !SamePath(current, target))
            {
                var aside = Path.Combine(root, ".jellyshare-moving-" + friend.Id.ToString("N"));
                if (TryMove(current, aside))
                {
                    owned[friend.Id] = aside;
                }
            }
        }

        foreach (var friend in friends)
        {
            var target = Path.Combine(root, names[friend.Id]);
            var current = owned.GetValueOrDefault(friend.Id);
            if (current is not null && !SamePath(current, target))
            {
                if (!Directory.Exists(target) && TryMove(current, target))
                {
                    moved = true;
                }
                else
                {
                    target = current; // name still taken (a departed friend's leftovers): next sync
                }
            }

            Directory.CreateDirectory(target);
            WriteMarker(target, friend.Id);
            paths[friend.Id] = target;
        }

        return paths;
    }

    /// <summary>
    /// Clears out friend folders not in <paramref name="current"/> (friends removed or turned
    /// off). Only what Jellyshare wrote is deleted; a folder still holding anything else stays.
    /// </summary>
    public void RemoveOthers(string root, IEnumerable<string> current, ISet<string> changedFolders)
    {
        var keep = new HashSet<string>(current.Select(Full), StringComparer.OrdinalIgnoreCase);
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (keep.Contains(Full(dir)) || !TryGetOwner(dir, out _))
            {
                continue;
            }

            foreach (var gone in _files.RemoveFoldersExcept(dir, new HashSet<string>()))
            {
                changedFolders.Add(gone);
            }

            try
            {
                File.Delete(Path.Combine(dir, MarkerFileName));
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir);
                }
                else
                {
                    WriteMarker(dir, Guid.Empty); // still recognisable as Jellyshare's, so not "yours"
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Jellyshare: could not remove {Dir}", dir);
            }
        }
    }

    private bool TryMove(string from, string to)
    {
        try
        {
            Directory.Move(from, to);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Jellyshare: could not rename {Old} to {New}", from, to);
            return false;
        }
    }

    private static void WriteMarker(string dir, Guid friendId)
    {
        var marker = Path.Combine(dir, MarkerFileName);
        var text = friendId.ToString("N");
        if (!File.Exists(marker) || File.ReadAllText(marker).Trim() != text)
        {
            if (File.Exists(marker))
            {
                File.SetAttributes(marker, FileAttributes.Normal); // Windows won't overwrite a hidden file
            }

            File.WriteAllText(marker, text);
        }

        // Out of sight in Explorer too (the leading dot already keeps Jellyfin away from it).
        if (OperatingSystem.IsWindows() && !File.GetAttributes(marker).HasFlag(FileAttributes.Hidden))
        {
            File.SetAttributes(marker, File.GetAttributes(marker) | FileAttributes.Hidden);
        }
    }

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SamePath(string a, string b) => string.Equals(Full(a), Full(b), StringComparison.OrdinalIgnoreCase);
}
