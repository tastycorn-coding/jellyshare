using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Jellyshare.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Keeps a friend's items out of "Recently Added" when <see cref="FriendServer.HideFromNew"/> is on.
/// Jellyfin picks recently added items by date added, so hidden friends' items get a date added
/// of 2000-01-01. Unhiding restores the date their .strm file was created.
/// </summary>
public class NewMediaVisibility : IHostedService
{
    /// <summary>Date added for hidden items: old enough never to be "recent".</summary>
    public static readonly DateTime HiddenDate = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly BaseItemKind[] Kinds = { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode };

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<NewMediaVisibility> _logger;

    public NewMediaVisibility(ILibraryManager libraryManager, ILogger<NewMediaVisibility> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemAdded;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Brings every item of one friend in line with their setting. Returns how many changed.
    /// </summary>
    public async Task<int> ApplyAsync(FriendServer friend, CancellationToken cancellationToken)
    {
        var folders = FriendFolders(friend);
        if (folders.Count == 0)
        {
            return 0;
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = Kinds, Recursive = true })
            .Where(i => i.Path is not null && folders.Any(f => IsInside(i.Path, f)));

        var changed = 0;
        foreach (var item in items)
        {
            if (await ApplyToItemAsync(item, friend.HideFromNew, cancellationToken).ConfigureAwait(false))
            {
                changed++;
            }
        }

        return changed;
    }

    private async void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var item = e.Item;
            if (item.Path is null || !Kinds.Contains(item.GetBaseItemKind()))
            {
                return;
            }

            var friend = FriendOwning(item.Path);
            if (friend is { HideFromNew: true })
            {
                await ApplyToItemAsync(item, true, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Jellyshare: could not hide {Path} from Recently Added", e.Item?.Path);
        }
    }

    private async Task<bool> ApplyToItemAsync(BaseItem item, bool hide, CancellationToken cancellationToken)
    {
        var wanted = hide ? HiddenDate : OriginalDate(item.Path);
        if (item.DateCreated == wanted)
        {
            return false;
        }

        item.DateCreated = wanted;
        var parent = item.GetParent();
        if (parent is null)
        {
            return false;
        }

        await _libraryManager.UpdateItemAsync(item, parent, ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>When Jellyshare wrote the file or folder, which is what Jellyfin uses by default.</summary>
    private static DateTime OriginalDate(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetCreationTimeUtc(path) : Directory.GetCreationTimeUtc(path);
        }
        catch (IOException)
        {
            return DateTime.UtcNow;
        }
    }

    /// <summary>The friend whose Jellyshare folder contains this path, if any.</summary>
    private static FriendServer? FriendOwning(string path)
    {
        var config = Plugin.Instance?.Configuration;
        return config?.Friends.FirstOrDefault(f => FriendFolders(f).Any(folder => IsInside(path, folder)));
    }

    private static List<string> FriendFolders(FriendServer friend)
    {
        var config = Plugin.Instance?.Configuration;
        var folders = new List<string>();
        foreach (var root in new[] { config?.LibraryPath, config?.ShowsLibraryPath })
        {
            if (!string.IsNullOrWhiteSpace(root))
            {
                folders.Add(Path.Combine(Path.GetFullPath(root.Trim()), friend.Id.ToString("N")));
            }
        }

        return folders;
    }

    private static bool IsInside(string path, string folder)
    {
        var full = Path.GetFullPath(path);
        return full.Equals(folder, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
