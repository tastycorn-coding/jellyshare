using System;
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
        foreach (var video in JellyshareLibrary.Items(_libraryManager, Kinds).OfType<Video>())
        {
            // The list is for deciding only; what gets saved is the complete item.
            if (WantedDate(video) is not null
                && _libraryManager.GetItemById(video.Id) is Video full
                && await ApplyToItemAsync(full, cancellationToken).ConfigureAwait(false))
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

    private async Task<bool> ApplyToItemAsync(Video video, CancellationToken cancellationToken)
    {
        if (WantedDate(video) is not { } wanted || video.GetParent() is not { } parent)
        {
            return false;
        }

        video.DateCreated = wanted;
        await _libraryManager.UpdateItemAsync(video, parent, ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>The date added this item should have, or null if it's fine as it is or not one of ours.</summary>
    private static DateTime? WantedDate(Video video)
    {
        if (!DirectRouter.TryParseStreamPath(video.ShortcutPath, out var friendId, out _))
        {
            return null;
        }

        var hide = Plugin.Instance?.Configuration.Friends.FirstOrDefault(f => f.Id == friendId)?.HideFromNew ?? false;
        var hidden = video.DateCreated == HiddenDate;
        if (hide == hidden)
        {
            return null; // also: never rewrite dates Jellyfin chose, only undo our own change
        }

        return hide ? HiddenDate : OriginalDate(video.Path);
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
