using System;
using Jellyfin.Plugin.Jellyshare.Api;
using Jellyfin.Plugin.Jellyshare.Remote;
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
        serviceCollection.AddSingleton<FriendClient>();
        serviceCollection.AddSingleton<FriendSyncService>();
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<PlaybackInfoFilter>());
    }
}
