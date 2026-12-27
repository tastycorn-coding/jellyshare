using System;
using System.Net;
using System.Net.Http;
using System.Threading;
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
        // API calls: lists of thousands of items, so ask for them compressed.
        AddClient(serviceCollection, FriendClient.HttpClientName, h => h.AutomaticDecompression = DecompressionMethods.All);

        // Streams: redirects are followed by hand, without our login headers (friends of friends),
        // and only to public addresses once they lead away from the friend's server.
        AddClient(serviceCollection, FriendClient.StreamClientName);
        AddClient(serviceCollection, FriendClient.RedirectClientName, h =>
        {
            h.UseProxy = false; // the address check needs to see the real server
            h.ConnectCallback = NetworkRules.ConnectToPublicAddressAsync;
        });
        serviceCollection.AddSingleton<FriendClient>();
        serviceCollection.AddSingleton<FriendStreamProxy>();
        serviceCollection.AddSingleton<FriendSyncService>();
        serviceCollection.AddSingleton<DirectLinkTracker>();
        serviceCollection.AddSingleton<PlaybackGrants>();
        serviceCollection.AddSingleton<ShareAccess>();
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
        });
    }

    /// <summary>
    /// A client that never follows redirects by itself (a friend's server can't point this one
    /// elsewhere), gives up on a dead server quickly, and keeps connections open between requests,
    /// so a seek doesn't start with a new handshake across the internet.
    /// </summary>
    private static void AddClient(IServiceCollection services, string name, Action<SocketsHttpHandler>? configure = null) =>
        services.AddHttpClient(name, c => c.Timeout = TimeSpan.FromMinutes(5))
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                var handler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    ConnectTimeout = TimeSpan.FromSeconds(10),
                    PooledConnectionLifetime = TimeSpan.FromMinutes(15), // notice when an address changes
                    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
                };
                configure?.Invoke(handler);
                return handler;
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan); // the pool above replaces the factory's 2-minute one
}
