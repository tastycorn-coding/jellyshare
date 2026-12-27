using System;
using System.Net;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyshare.Tests;

public class NetworkRulesTests
{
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
    public void Jellyfins_own_loopback_requests_are_served()
    {
        Assert.True(NetworkRules.IsFromThisMachine(Request("127.0.0.1", "127.0.0.1:8096")));
        Assert.True(NetworkRules.IsFromThisMachine(Request("::1", "localhost:8096")));
    }

    [Theory]
    [InlineData("X-Forwarded-For", "203.0.113.9")]
    [InlineData("X-Forwarded-Host", "jf.example.com")]
    [InlineData("Cf-Connecting-IP", "203.0.113.9")]
    [InlineData("Via", "1.1 caddy")]
    public void Proxied_requests_are_refused(string header, string value)
    {
        Assert.False(NetworkRules.IsFromThisMachine(Request("127.0.0.1", "127.0.0.1:8096", (header, value))));
    }

    [Fact]
    public void A_proxy_passing_the_public_name_is_refused_even_without_forwarding_headers()
    {
        Assert.False(NetworkRules.IsFromThisMachine(Request("127.0.0.1", "jf.example.com")));
    }

    [Fact]
    public void Other_machines_are_refused()
    {
        Assert.False(NetworkRules.IsFromThisMachine(Request("192.168.1.20", "127.0.0.1:8096")));
    }

    [Theory]
    [InlineData("https://friend.example.com/Videos/1/stream", true)] // their own server
    [InlineData("https://owner.example.org/Jellyshare/Direct/x/y", true)] // friend of a friend
    [InlineData("http://owner.example.org/x", false)]
    [InlineData("https://127.0.0.1/x", false)]
    [InlineData("https://localhost/x", false)]
    [InlineData("https://192.168.1.1/admin", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://[fd00::1]/x", false)]
    [InlineData("https://100.100.1.1/x", false)] // Tailscale
    [InlineData("https://[::ffff:192.168.1.1]/x", false)]
    public void Redirects_never_lead_into_your_network(string target, bool allowed)
    {
        Assert.Equal(allowed, NetworkRules.IsSafeRedirect(new Uri("https://friend.example.com/Videos/1/stream"), new Uri(target)));
    }

    [Theory]
    [InlineData("https://jf.example.com", true)]
    [InlineData("http://192.168.1.20:8096", true)]
    [InlineData("http://10.0.0.5:8096", true)]
    [InlineData("http://172.20.0.2:8096", true)]
    [InlineData("http://localhost:8096", true)]
    [InlineData("http://[fd00::5]:8096", true)]
    [InlineData("http://jf.example.com", false)]
    [InlineData("http://8.8.8.8", false)]
    [InlineData("http://172.32.0.1", false)]
    [InlineData("ftp://192.168.1.20", false)]
    public void Passwords_only_go_over_https_or_your_own_network(string url, bool allowed)
    {
        Assert.Equal(allowed, NetworkRules.IsSafeAddress(new Uri(url)));
    }

    [Theory]
    [InlineData("203.0.114.9", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("64:ff9b::808:808", true)] // 8.8.8.8 on an IPv6-only network
    [InlineData("64:ff9b::c0a8:101", false)] // 192.168.1.1 dressed up as IPv6
    [InlineData("2002:c0a8:101::1", false)]
    [InlineData("::", false)]
    [InlineData("::1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("239.255.255.250", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("fe80::1", false)]
    public void Only_addresses_out_on_the_internet_count_as_public(string ip, bool isPublic)
    {
        Assert.Equal(isPublic, NetworkRules.IsPublicAddress(IPAddress.Parse(ip)));
    }

    [Fact]
    public void A_friend_on_your_own_network_can_redirect_within_their_server()
    {
        var friend = new Uri("http://192.168.1.50:8096/Videos/1/stream");
        Assert.True(NetworkRules.IsSafeRedirect(friend, new Uri("http://192.168.1.50:8096/other")));
        Assert.False(NetworkRules.IsSafeRedirect(friend, new Uri("http://192.168.1.1/")));
    }
}
