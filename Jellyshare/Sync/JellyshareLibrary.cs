using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Jellyshare.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>Finds what Jellyfin's library holds inside (or outside) Jellyshare's own folders.</summary>
public static class JellyshareLibrary
{
    /// <summary>The Jellyshare folders that are set, as full paths.</summary>
    public static List<string> Roots(PluginConfiguration? config) =>
        new[] { config?.LibraryPath, config?.ShowsLibraryPath }
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r!.Trim())))
            .ToList();

    /// <summary>
    /// A query that loads only what deciding needs: names, numbers, provider ids and paths, without
    /// images and everyone's watched status. Never save an item loaded this way, since what wasn't
    /// loaded would be lost; get it again with GetItemById first.
    /// </summary>
    public static InternalItemsQuery ReadOnlyQuery(params BaseItemKind[] kinds) => new()
    {
        IncludeItemTypes = kinds,
        Recursive = true,
        IsVirtualItem = false,
        DtoOptions = new DtoOptions(false)
        {
            Fields = new[] { ItemFields.ProviderIds },
            EnableImages = false,
            EnableUserData = false,
        },
    };

    /// <summary>
    /// Friends' items of these kinds, read-only (see <see cref="ReadOnlyQuery"/>). Asked for by
    /// folder, so your own library, however big, isn't walked item by item.
    /// </summary>
    public static IReadOnlyList<BaseItem> Items(ILibraryManager libraryManager, params BaseItemKind[] kinds)
    {
        var roots = Roots(Plugin.Instance?.Configuration);
        if (roots.Count == 0)
        {
            return Array.Empty<BaseItem>();
        }

        var query = ReadOnlyQuery(kinds);
        if (TryFindFolders(libraryManager, roots, out var folders))
        {
            query.AncestorIds = folders;
            var found = libraryManager.GetItemList(query);
            if (found.Count > 0)
            {
                return found;
            }

            query.AncestorIds = Array.Empty<Guid>(); // known, but nothing linked under them: make sure
        }

        return libraryManager.GetItemList(query)
            .Where(i => i.Path is not null && roots.Any(r => FriendSyncService.IsInside(i.Path, r)))
            .ToList();
    }

    /// <summary>
    /// The library folders that hold friends' items. For movies that is the Jellyshare folder; for
    /// shows it is each friend's folder in it, since the one above isn't part of the library
    /// (<see cref="ShowLibraryFolders"/>). False if Jellyfin knows neither for one of the roots.
    /// </summary>
    private static bool TryFindFolders(ILibraryManager libraryManager, List<string> roots, out Guid[] folders)
    {
        var found = new List<Guid>();
        folders = Array.Empty<Guid>();
        foreach (var root in roots)
        {
            var known = Directory.Exists(root)
                ? Directory.EnumerateDirectories(root).Where(d => FriendFolders.TryGetOwner(d, out _)).Prepend(root)
                : new[] { root };
            var ids = known.Select(d => libraryManager.FindByPath(d, true)).OfType<BaseItem>().Select(i => i.Id).ToList();
            if (ids.Count == 0)
            {
                return false;
            }

            found.AddRange(ids);
        }

        folders = found.ToArray();
        return true;
    }
}
