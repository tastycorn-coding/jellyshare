using System;
using System.Net;
using System.Security.Claims;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyshare.Tests;

/// <summary>Who may stream friends' media when an app sends no login.</summary>
public class PlaybackAccessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 20, 0, 0, TimeSpan.Zero);
    private static readonly Guid Item = Guid.NewGuid();
    private static readonly Viewer Kid = new(Guid.NewGuid(), "Jellyfin Roku");

    private static HttpContext Request(string remoteIp, string host, params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        context.Request.Host = new HostString(host);
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context;
    }

    [Fact]
    public void An_app_without_a_login_is_known_by_where_it_asked_from()
    {
        var grants = new PlaybackGrants();
        grants.Allow(Item, Kid, "session1", "place A", Now);

        Assert.Equal(Kid, grants.Use(Item, null, "place A", Now.AddMinutes(1)));
        Assert.Null(grants.Use(Item, null, "place B", Now.AddMinutes(1)));
        Assert.Null(grants.Use(Guid.NewGuid(), null, "place A", Now.AddMinutes(1)));
    }

    [Fact]
    public void An_app_that_moved_network_is_known_by_its_play_session()
    {
        var grants = new PlaybackGrants();
        grants.Allow(Item, Kid, "session1", "place A", Now);

        Assert.Equal(Kid, grants.Use(Item, "session1", "place B", Now.AddMinutes(1)));
        Assert.Null(grants.Use(Item, "guess", "place B", Now.AddMinutes(1)));
        Assert.Null(grants.Use(Guid.NewGuid(), "session1", "place B", Now.AddMinutes(1)));
    }

    [Fact]
    public void Watching_keeps_a_grant_alive_and_leaving_it_ends_it()
    {
        var grants = new PlaybackGrants();
        grants.Allow(Item, Kid, null, "place A", Now);

        Assert.NotNull(grants.Use(Item, null, "place A", Now.AddHours(11)));
        Assert.NotNull(grants.Use(Item, null, "place A", Now.AddHours(22)));
        Assert.Null(grants.Use(Item, null, "place A", Now.AddHours(35)));
    }

    [Fact]
    public void Two_people_behind_the_same_tunnel_are_told_apart()
    {
        var kid = PlaybackGrants.CallerOf(Request("127.0.0.1", "jf.example.com", ("Cf-Connecting-IP", "203.0.113.9")));
        var stranger = PlaybackGrants.CallerOf(Request("127.0.0.1", "jf.example.com", ("Cf-Connecting-IP", "198.51.100.7")));
        Assert.NotEqual(kid, stranger);
    }

    [Theory]
    [InlineData("Jellyfin Roku, Kodi", "Jellyfin Roku", true)]
    [InlineData("roku", "Jellyfin Roku", true)]
    [InlineData("Kodi", "Jellyfin Roku", false)]
    [InlineData("", "Jellyfin Roku", false)]
    [InlineData("Kodi", null, false)]
    public void Apps_on_the_relay_list_are_recognised(string list, string? app, bool relays)
    {
        Assert.Equal(relays, DirectRouter.IsRelayOnlyApp(list, app));
    }

    [Theory]
    [InlineData("192.168.1.20", "192.168.1.5:8096", true)]
    [InlineData("192.168.1.20", "nas:8096", true)]
    [InlineData("192.168.1.20", "nas.local:8096", true)]
    [InlineData("127.0.0.1", "localhost:8096", true)]
    [InlineData("192.168.1.20", "jf.example.com", false)] // a proxy that adds no headers
    [InlineData("203.0.113.9", "192.168.1.5:8096", false)]
    [InlineData("203.0.113.9", "203.0.113.1:8096", false)]
    public void Devices_at_home_are_recognised(string remoteIp, string host, bool home)
    {
        Assert.Equal(home, NetworkRules.IsFromHomeNetwork(Request(remoteIp, host)));
        Assert.False(NetworkRules.IsFromHomeNetwork(Request(remoteIp, host, ("X-Forwarded-For", "192.168.1.20"))));
    }

    [Fact]
    public void Another_jellyshare_is_a_friend_even_without_a_registration()
    {
        static ClaimsPrincipal User(string client) => new(new ClaimsIdentity(new[]
        {
            new Claim("Jellyfin-UserId", Kid.UserId.ToString("N")),
            new Claim("Jellyfin-Client", client),
        }));

        Assert.True(ReshareRules.IsFriend(User("Jellyshare")));
        Assert.False(ReshareRules.IsFriend(User("Jellyfin Web")));
        Assert.False(ReshareRules.IsFriend(new ClaimsPrincipal()));
    }
}
