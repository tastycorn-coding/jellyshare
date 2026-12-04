using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Keeps a friend's items out of "Recently Added" when <see cref="FriendServer.HideFromNew"/> is on.
/// Jellyfin picks recently added items by date added, so hidden friends' movies and episodes get a
/// date added of 2000-01-01. Unhiding restores the date their .strm file was created.
/// The owning friend is read from each item's .strm address.
/// </summary>
public class NewMediaVisibility : IHostedService
{
    /// <summary>Date added for hidden items: old enough never to be "recent".</summary>
    public static readonly DateTime HiddenDate = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly BaseItemKind[] Kinds = { BaseItemKind.Movie, BaseItemKind.Episode };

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
    /// Brings every Jellyshare item in line with its friend's setting. Only items whose date needs
    /// to change are written. Returns how many changed.
    /// </summary>
    public async Task<int> ApplyAllAsync(CancellationToken cancellationToken)
    {
        var changed = 0;
        foreach (var video in JellyshareItems())
        {
            if (await ApplyToItemAsync(video, cancellationToken).ConfigureAwait(false))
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
            if (e.Item is Video { IsShortcut: true } video && Kinds.Contains(video.GetBaseItemKind()))
            {
                await ApplyToItemAsync(video, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Jellyshare: could not set Recently Added visibility for {Path}", e.Item?.Path);
        }
    }

    private IEnumerable<Video> JellyshareItems() => JellyshareItems(_libraryManager);

    /// <summary>
    /// Jellyshare's movies and episodes. Queried under the Jellyshare folders when Jellyfin knows
    /// them, so a big library isn't walked item by item.
    /// </summary>
    internal static IEnumerable<Video> JellyshareItems(ILibraryManager libraryManager)
    {
        var config = Plugin.Instance?.Configuration;
        var roots = new[] { config?.LibraryPath, config?.ShowsLibraryPath }
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r!.Trim())))
            .ToList();
        if (roots.Count == 0)
        {
            return Enumerable.Empty<Video>();
        }

        var folders = roots.Select(r => libraryManager.FindByPath(r, true)).ToList();
        var query = new InternalItemsQuery { IncludeItemTypes = Kinds, Recursive = true, IsVirtualItem = false };
        if (folders.All(f => f is not null))
        {
            query.AncestorIds = folders.Select(f => f!.Id).ToArray();
            var fast = libraryManager.GetItemList(query).OfType<Video>().Where(v => v.IsShortcut).ToList();
            if (fast.Count > 0)
            {
                return fast;
            }

            query.AncestorIds = Array.Empty<Guid>(); // folder found but not linked as an ancestor: fall back
        }

        return libraryManager.GetItemList(query)
            .Where(i => i.Path is not null && roots.Any(r => FriendSyncService.IsInside(i.Path, r)))
            .OfType<Video>()
            .Where(v => v.IsShortcut);
    }

    private async Task<bool> ApplyToItemAsync(Video video, CancellationToken cancellationToken)
    {
        if (!DirectRouter.TryParseStreamPath(video.ShortcutPath, out var friendId, out _))
        {
            return false; // not one of ours
        }

        var hide = Plugin.Instance?.Configuration.Friends.FirstOrDefault(f => f.Id == friendId)?.HideFromNew ?? false;
        DateTime wanted;
        if (hide)
        {
            if (video.DateCreated == HiddenDate)
            {
                return false;
            }

            wanted = HiddenDate;
        }
        else
        {
            // Only undo our own change; never rewrite dates Jellyfin chose.
            if (video.DateCreated != HiddenDate)
            {
                return false;
            }

            wanted = OriginalDate(video.Path);
        }

        var parent = video.GetParent();
        if (parent is null)
        {
            return false;
        }

        video.DateCreated = wanted;
        await _libraryManager.UpdateItemAsync(video, parent, ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>When Jellyshare wrote the file, which is what Jellyfin uses by default.</summary>
    private static DateTime OriginalDate(string path)
    {
        try
        {
            return File.GetCreationTimeUtc(path);
        }
        catch (IOException)
        {
            return DateTime.UtcNow;
        }
    }
}
