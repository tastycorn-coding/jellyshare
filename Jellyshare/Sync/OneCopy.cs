using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Keeps every movie and show showing once, without anyone sorting anything by hand:
///  - When you add (or remove) a movie or episode of your own, a sync runs a few minutes later,
///    so a friend's copy of it goes away (or fills the gap) the same day instead of at 3am.
///  - The library holding the Jellyshare Shows folder gets Jellyfin's "merge series spread across
///    folders" option, so a show you partly own and the friends' episodes of it are one show.
/// </summary>
public class OneCopy : IHostedService, IDisposable
{
    /// <summary>Waits this long after the last change, so a library scan adding hundreds of files causes one sync.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(3);

    private readonly ILibraryManager _libraryManager;
    private readonly ITaskManager _taskManager;
    private readonly ILogger<OneCopy> _logger;
    private readonly Timer _timer;

    public OneCopy(ILibraryManager libraryManager, ITaskManager taskManager, ILogger<OneCopy> logger)
    {
        _libraryManager = libraryManager;
        _taskManager = taskManager;
        _logger = logger;
        _timer = new Timer(_ => QueueSync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemChanged;
        _libraryManager.ItemRemoved += OnItemChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemChanged;
        _libraryManager.ItemRemoved -= OnItemChanged;
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Turns on series merging for every library that holds the Jellyshare Shows folder or a friend folder in it.
    /// Returns true if any library changed; it then needs a scan for existing shows to merge.
    /// </summary>
    public bool EnsureSeriesMerging(string showRoot)
    {
        var changed = false;
        foreach (var library in _libraryManager.GetVirtualFolders())
        {
            if (!library.Locations.Any(l => IsSameOrInside(showRoot, l) || IsSameOrInside(l, showRoot))
                || !Guid.TryParse(library.ItemId, out var id)
                || _libraryManager.GetItemById(id) is not CollectionFolder folder)
            {
                continue;
            }

            var options = folder.GetLibraryOptions();
            if (options.EnableAutomaticSeriesGrouping)
            {
                continue;
            }

            options.EnableAutomaticSeriesGrouping = true;
            folder.UpdateLibraryOptions(options);
            _logger.LogInformation("Jellyshare: turned on merging series across folders in {Library}, so each show appears once", library.Name);
            changed = true;
        }

        return changed;
    }

    /// <summary>One of yours: a real movie or episode outside the Jellyshare folders.</summary>
    public static bool IsYourOwn(BaseItem item, IReadOnlyList<string> jellyshareRoots) =>
        item is Movie or Episode
        && item is not Video { IsShortcut: true }
        && !item.IsVirtualItem
        && item.Path is not null
        && !jellyshareRoots.Any(r => FriendSyncService.IsInside(item.Path, r));

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.Friends.Any(f => f.Enabled))
        {
            return;
        }

        var roots = new[] { config.LibraryPath, config.ShowsLibraryPath }
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Trim())))
            .ToList();
        if (roots.Count > 0 && e.Item is not null && IsYourOwn(e.Item, roots))
        {
            _timer.Change(Quiet, Timeout.InfiniteTimeSpan); // restart the wait
        }
    }

    private void QueueSync()
    {
        try
        {
            _taskManager.QueueScheduledTask<SyncTask>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Jellyshare: could not queue a sync after library changes");
        }
    }

    private static bool IsSameOrInside(string path, string location)
    {
        try
        {
            return FriendSyncService.IsInside(path, Path.TrimEndingDirectorySeparator(Path.GetFullPath(location)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
