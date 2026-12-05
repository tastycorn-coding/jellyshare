using System;
using Jellyfin.Plugin.Jellyshare.Api;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Jellyfin.Plugin.Jellyshare.Sync;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Jellyshare;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // API calls: no automatic redirects (a friend's server can't point this one elsewhere), and a
        // cap on how much one answer may hold.
        serviceCollection.AddHttpClient(FriendClient.HttpClientName, c =>
            {
                c.Timeout = TimeSpan.FromMinutes(5);
                c.MaxResponseContentBufferSize = 256 * 1024 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });

        // Streams: redirects are followed by hand, without our login headers (friends of friends).
        serviceCollection.AddHttpClient(FriendClient.StreamClientName, c => c.Timeout = TimeSpan.FromMinutes(5))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        serviceCollection.AddSingleton<FriendClient>();
        serviceCollection.AddSingleton<FriendStreamProxy>();
        serviceCollection.AddSingleton<FriendSubtitles>();
        serviceCollection.AddSingleton<FriendSyncService>();
        serviceCollection.AddSingleton<LibrarySetup>();
        serviceCollection.AddSingleton<DirectLinkTracker>();
        serviceCollection.AddSingleton<NewMediaVisibility>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<NewMediaVisibility>());
        serviceCollection.AddSingleton<OfflineFriends>();
        serviceCollection.AddSingleton<OneCopy>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<OneCopy>());
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<OfflineFriends>());
        serviceCollection.Configure<MvcOptions>(options =>
        {
            options.Filters.Add<PlaybackInfoFilter>();
            options.Filters.Add<DirectStreamRedirectFilter>();
            options.Filters.Add<SubtitleFilter>();
        });
    }
}
