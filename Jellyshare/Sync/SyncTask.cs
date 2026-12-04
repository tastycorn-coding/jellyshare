using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Shows up under Dashboard → Scheduled Tasks. Runs daily at 3am by default.
/// </summary>
public class SyncTask : IScheduledTask
{
    private readonly FriendSyncService _sync;

    public SyncTask(FriendSyncService sync)
    {
        _sync = sync;
    }

    public string Name => "Sync friends' libraries";

    public string Key => "JellyshareSync";

    public string Description => "Imports movies from friends' Jellyfin servers and removes ones that are gone or that you now own.";

    public string Category => "Jellyshare";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _sync.SyncAsync(progress, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // Daily at 3am server time. Setup changes (adding a friend, saving folders) also queue a sync.
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks,
        };
    }
}
