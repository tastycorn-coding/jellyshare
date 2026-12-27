using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Hides a friend's movies and episodes while their server is offline, so nothing shows that
/// won't play.
///
/// Each friend is checked every few minutes. After <see cref="FailuresBeforeOffline"/> failed
/// checks in a row their items get the tag <see cref="Tag"/>, which is added to every user's blocked
/// tags, so Jellyfin itself leaves them out everywhere (browsing, search, Latest, Next Up) in every
/// app. A season or show is tagged too once all of its episodes are. The first successful check
/// removes the tags again; nothing else about the items changes, watched status included.
/// </summary>
public class OfflineFriends : IHostedService, IDisposable
{
    /// <summary>The tag on hidden items, and blocked for every user.</summary>
    public const string Tag = "Jellyshare offline";

    /// <summary>Failed checks in a row before a friend counts as offline; one blip doesn't hide anything.</summary>
    public const int FailuresBeforeOffline = 2;

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(20);

    /// <summary>With nothing changed, items are still gone over this often, in case a refresh dropped a tag.</summary>
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromHours(1);

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly FriendClient _friendClient;
    private readonly ILogger<OfflineFriends> _logger;
    private readonly ConcurrentDictionary<Guid, int> _failures = new();
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private HashSet<Guid>? _applied;
    private DateTime _appliedAt;

    public OfflineFriends(ILibraryManager libraryManager, IUserManager userManager, FriendClient friendClient, ILogger<OfflineFriends> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _friendClient = friendClient;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemAdded;
        _loop = Task.Run(() => LoopAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await Task.WhenAny(_loop, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _stop.Dispose();
        _applyLock.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Counts one check result for a friend. Returns true when the friend just went offline or
    /// came back, so the tags need applying.
    /// </summary>
    public bool Report(Guid friendId, bool reachable, DateTime now)
    {
        var plugin = Plugin.Instance;
        var friend = plugin?.Configuration.Friends.FirstOrDefault(f => f.Id == friendId);
        if (plugin is null || friend is null)
        {
            return false;
        }

        if (reachable)
        {
            _failures[friendId] = 0;
            if (friend.OfflineSince is null)
            {
                return false;
            }

            plugin.Mutate(_ => friend.OfflineSince = null);
            _logger.LogInformation("Jellyshare: {Friend} is back online", friend.Name);
            return true;
        }

        var failures = _failures.AddOrUpdate(friendId, 1, (_, n) => n + 1);
        if (failures < FailuresBeforeOffline || friend.OfflineSince is not null)
        {
            return false;
        }

        plugin.Mutate(_ => friend.OfflineSince = now);
        _logger.LogInformation("Jellyshare: {Friend} is offline; hiding their movies and episodes", friend.Name);
        return true;
    }

    /// <summary>
    /// Brings every Jellyshare item's tag in line with which friends are offline. Cheap when
    /// everyone is online and nothing is tagged. Returns how many items changed.
    /// </summary>
    public async Task<int> ApplyAllAsync(CancellationToken cancellationToken)
    {
        await _applyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var offline = OfflineFriendIds();
            _applied = null;
            var tagged = _libraryManager.GetItemList(new InternalItemsQuery { Tags = new[] { Tag }, Recursive = true }).ToList();
            if (offline.Count == 0 && tagged.Count == 0)
            {
                (_applied, _appliedAt) = (offline, DateTime.UtcNow);
                return 0;
            }

            if (offline.Count > 0)
            {
                await BlockTagForAllUsersAsync().ConfigureAwait(false);
            }

            var wanted = offline.Count == 0 ? new HashSet<Guid>() : ItemsToHide(offline);
            var changed = 0;
            foreach (var item in tagged.Where(i => !wanted.Contains(i.Id)))
            {
                changed += await SetTagAsync(item, false, cancellationToken).ConfigureAwait(false) ? 1 : 0;
            }

            var already = tagged.Select(i => i.Id).ToHashSet();
            foreach (var id in wanted.Where(id => !already.Contains(id)))
            {
                if (_libraryManager.GetItemById(id) is { } item)
                {
                    changed += await SetTagAsync(item, true, cancellationToken).ConfigureAwait(false) ? 1 : 0;
                }
            }

            (_applied, _appliedAt) = (offline, DateTime.UtcNow);
            return changed;
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>
    /// The seasons and shows to hide: those whose episodes are all hidden. A show you partly own,
    /// or that another friend who is online fills in, stays.
    /// </summary>
    public static HashSet<Guid> HiddenParents(IEnumerable<(Guid SeasonId, Guid SeriesId, bool Hidden)> episodes)
    {
        var result = new HashSet<Guid>();
        var list = episodes.ToList();
        foreach (var group in list.Where(e => e.SeasonId != Guid.Empty).GroupBy(e => e.SeasonId))
        {
            if (group.All(e => e.Hidden))
            {
                result.Add(group.Key);
            }
        }

        foreach (var group in list.Where(e => e.SeriesId != Guid.Empty).GroupBy(e => e.SeriesId))
        {
            if (group.All(e => e.Hidden))
            {
                result.Add(group.Key);
            }
        }

        return result;
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Whatever was offline when the server stopped stays hidden until a check says otherwise.
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await CheckAllAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Jellyshare: checking friends' servers failed");
                }

                await Task.Delay(CheckInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Server shutting down.
        }
    }

    private async Task CheckAllAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return;
        }

        var friends = config.Friends.Where(f => f.Enabled).ToList();
        var results = await Task.WhenAll(friends.Select(f => _friendClient.PingAsync(f, PingTimeout, cancellationToken))).ConfigureAwait(false);

        var now = DateTime.UtcNow;
        var changed = false;
        for (var i = 0; i < friends.Count; i++)
        {
            changed |= Report(friends[i].Id, results[i], now);
        }

        // Going over every item is only needed when who's offline changed, which includes the
        // setting being switched and the first check after a start.
        var offline = OfflineFriendIds();
        if (changed || _applied is not { } applied || !applied.SetEquals(offline)
            || (offline.Count > 0 && now - _appliedAt > RecheckInterval))
        {
            await ApplyAllAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (offline.Count > 0)
        {
            await BlockTagForAllUsersAsync().ConfigureAwait(false); // users added since
        }
    }

    private static HashSet<Guid> OfflineFriendIds()
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.HideOfflineFriends)
        {
            return new HashSet<Guid>();
        }

        return config.Friends.Where(f => f.Enabled && f.OfflineSince is not null).Select(f => f.Id).ToHashSet();
    }

    private HashSet<Guid> ItemsToHide(HashSet<Guid> offline)
    {
        var hide = new HashSet<Guid>();
        var series = new HashSet<Guid>();
        foreach (var video in JellyshareLibrary.Items(_libraryManager, BaseItemKind.Movie, BaseItemKind.Episode).OfType<Video>())
        {
            if (!DirectRouter.TryParseStreamPath(video.ShortcutPath, out var friendId, out _) || !offline.Contains(friendId))
            {
                continue;
            }

            hide.Add(video.Id);
            if (video is Episode episode && episode.SeriesId != Guid.Empty)
            {
                series.Add(episode.SeriesId);
            }
        }

        if (series.Count == 0)
        {
            return hide;
        }

        // Every real episode of those shows, yours and other friends' included.
        var query = JellyshareLibrary.ReadOnlyQuery(BaseItemKind.Episode);
        query.AncestorIds = series.ToArray();
        var episodes = _libraryManager.GetItemList(query)
            .OfType<Episode>()
            .Select(e => (e.SeasonId, e.SeriesId, hide.Contains(e.Id)));

        hide.UnionWith(HiddenParents(episodes));
        return hide;
    }

    private async Task<bool> SetTagAsync(BaseItem item, bool tagged, CancellationToken cancellationToken)
    {
        var has = item.Tags.Contains(Tag, StringComparer.OrdinalIgnoreCase);
        if (has == tagged || item.GetParent() is not { } parent)
        {
            return false;
        }

        item.Tags = tagged
            ? item.Tags.Append(Tag).ToArray()
            : item.Tags.Where(t => !string.Equals(t, Tag, StringComparison.OrdinalIgnoreCase)).ToArray();
        await _libraryManager.UpdateItemAsync(item, parent, MediaBrowser.Controller.Library.ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Adds the tag to every user's blocked tags. Only ever added, never removed: it does nothing while no item has it.</summary>
    private async Task BlockTagForAllUsersAsync()
    {
        foreach (var user in _userManager.GetUsers().ToList())
        {
            var blocked = user.GetPreference(PreferenceKind.BlockedTags);
            if (blocked.Contains(Tag, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            user.SetPreference(PreferenceKind.BlockedTags, blocked.Append(Tag).ToArray());
            await _userManager.UpdateUserAsync(user).ConfigureAwait(false);
        }
    }

    /// <summary>A friend's new item while they're offline (rare: a sync while they were briefly reachable).</summary>
    private async void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            if (e.Item is Video { IsShortcut: true } video
                && DirectRouter.TryParseStreamPath(video.ShortcutPath, out var friendId, out _)
                && OfflineFriendIds().Contains(friendId))
            {
                await SetTagAsync(video, true, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Jellyshare: could not hide {Path}", e.Item?.Path);
        }
    }
}
