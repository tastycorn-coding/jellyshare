using System.Collections.Generic;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Xunit;

namespace Jellyshare.Tests;

public class InviteCodesTests
{
    [Fact]
    public void A_code_carries_the_address_and_token()
    {
        var token = InviteCodes.NewToken();
        var code = InviteCodes.Create("https://jf.example.com/", token);

        Assert.StartsWith(InviteCodes.Prefix, code);
        Assert.True(InviteCodes.TryParse(code, out var url, out var parsed));
        Assert.Equal("https://jf.example.com", url);
        Assert.Equal(token, parsed);
    }

    [Fact]
    public void Line_breaks_from_copying_are_ignored()
    {
        var code = InviteCodes.Create("https://jf.example.com", "abc123");
        var mangled = "  " + code[..20] + "\r\n" + code[20..] + "\n";

        Assert.True(InviteCodes.TryParse(mangled, out _, out var token));
        Assert.Equal("abc123", token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("jellyshare1:!!!")]
    [InlineData("jellyshare1:eyJVIjoiZmlsZTovLy9ldGMiLCJUIjoieCJ9")] // file:///etc
    public void Anything_else_is_refused(string? code)
    {
        Assert.False(InviteCodes.TryParse(code, out _, out _));
    }

    [Fact]
    public void Only_the_matching_token_hashes_the_same()
    {
        var token = InviteCodes.NewToken();
        Assert.Equal(InviteCodes.Hash(token), InviteCodes.Hash(" " + token.ToUpperInvariant() + " "));
        Assert.NotEqual(InviteCodes.Hash(token), InviteCodes.Hash(InviteCodes.NewToken()));
    }

    [Fact]
    public void Usernames_are_tidy_and_unique()
    {
        var taken = new HashSet<string> { "jellyshare-alice-smith" };

        Assert.Equal("jellyshare-alice-smith-2", InviteCodes.UserName("  Alice Smith!! ", taken.Contains));
        Assert.Equal("jellyshare-bob", InviteCodes.UserName("Bob", taken.Contains));
        Assert.Equal("jellyshare-friend", InviteCodes.UserName("☺", taken.Contains));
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
    public void Plain_http_only_on_your_own_network(string url, bool allowed)
    {
        Assert.Equal(allowed, InviteCodes.IsSafeAddress(new System.Uri(url)));
        Assert.Equal(allowed, InviteCodes.TryParse(InviteCodes.Create(url, "t"), out _, out _));
    }

    [Fact]
    public void Server_names_from_elsewhere_are_one_short_log_line()
    {
        Assert.Equal("Evilforged line", InviteCodes.ForLog("Evil\r\nforged line"));
        Assert.Equal(80, InviteCodes.ForLog(new string('x', 500)).Length);
        Assert.Equal("(unnamed server)", InviteCodes.ForLog(null));
    }
}
