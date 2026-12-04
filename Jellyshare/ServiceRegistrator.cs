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
        serviceCollection.AddHttpClient(FriendClient.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(5));

        // Streams: redirects are followed by hand, without our login headers (friends of friends).
        serviceCollection.AddHttpClient(FriendClient.StreamClientName, c => c.Timeout = TimeSpan.FromMinutes(5))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        serviceCollection.AddSingleton<FriendClient>();
        serviceCollection.AddSingleton<FriendStreamProxy>();
        serviceCollection.AddSingleton<FriendSyncService>();
        serviceCollection.AddSingleton<DirectLinkTracker>();
        serviceCollection.AddSingleton<NewMediaVisibility>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<NewMediaVisibility>());
        serviceCollection.Configure<MvcOptions>(options =>
        {
            options.Filters.Add<PlaybackInfoFilter>();
            options.Filters.Add<DirectStreamRedirectFilter>();
        });
    }
}
