using System;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Jellyfin.Plugin.Jellyshare.Sync;
using Xunit;

namespace Jellyshare.Tests;

public class DirectLinkTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 20, 0, 0, TimeSpan.Zero);

    private static FriendServer Friend() => new()
    {
        Url = "https://friend.example.com/",
        PeerId = "0123456789abcdef0123456789abcdef",
        PeerSecret = "s3cret",
    };

    [Fact]
    public void Created_link_verifies_on_the_friend_side()
    {
        var friend = Friend();
        var itemId = "AABBCCDDEEFF00112233445566778899";
        var url = new Uri(DirectLinks.Create(friend, itemId, Now));

        Assert.Equal("friend.example.com", url.Host);
        Assert.StartsWith("/Jellyshare/Direct/" + friend.PeerId + "/" + itemId, url.AbsolutePath);

        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        var t = long.Parse(query["t"]!);
        Assert.Equal(Now.ToUnixTimeSeconds(), t);

        // The friend side sees ids as lowercase "N" Guids; the signature must not depend on case.
        Assert.True(DirectLinks.SignatureMatches("s3cret", friend.PeerId, itemId.ToLowerInvariant(), t, query["sig"]));
    }

    [Fact]
    public void Signature_rejects_other_items_times_and_secrets()
    {
        var sig = DirectLinks.Sign("s3cret", "peer", "item", 1000);
        Assert.False(DirectLinks.SignatureMatches("s3cret", "peer", "other", 1000, sig));
        Assert.False(DirectLinks.SignatureMatches("s3cret", "peer", "item", 1001, sig));
        Assert.False(DirectLinks.SignatureMatches("rotated", "peer", "item", 1000, sig));
        Assert.False(DirectLinks.SignatureMatches("s3cret", "peer", "item", 1000, null));
    }

    [Fact]
    public void Max_age_is_24_hours_with_small_clock_skew()
    {
        var t = Now.ToUnixTimeSeconds();
        Assert.True(DirectLinks.WithinMaxAge(t, Now.AddHours(23.9), 24));
        Assert.False(DirectLinks.WithinMaxAge(t, Now.AddHours(24.1), 24));
        Assert.True(DirectLinks.WithinMaxAge(t, Now.AddMinutes(-4), 24));   // friend's clock 4 min behind
        Assert.False(DirectLinks.WithinMaxAge(t, Now.AddMinutes(-10), 24)); // link from the future
    }

    [Fact]
    public void Idle_limit_resets_on_each_play()
    {
        var tracker = new DirectLinkTracker();
        var t = Now.ToUnixTimeSeconds();

        Assert.True(tracker.TryTouch("a", t, Now.AddMinutes(1), 120, 24));
        Assert.True(tracker.TryTouch("a", t, Now.AddMinutes(110), 120, 24));  // watching
        Assert.True(tracker.TryTouch("a", t, Now.AddMinutes(220), 120, 24));  // 110 min pause: fine
        Assert.False(tracker.TryTouch("a", t, Now.AddMinutes(350), 120, 24)); // 130 min pause: expired
    }

    [Fact]
    public void Unused_link_expires_two_hours_after_creation()
    {
        var tracker = new DirectLinkTracker();
        var t = Now.ToUnixTimeSeconds();
        Assert.False(tracker.TryTouch("b", t, Now.AddMinutes(121), 120, 24));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8096/Jellyshare/Stream/0123456789abcdef0123456789abcdef/abc123?sig=x", "abc123")]
    [InlineData("http://127.0.0.1:8096/jellyfin/Jellyshare/Stream/0123456789abcdef0123456789abcdef/abc123", "abc123")]
    [InlineData("http://127.0.0.1:8096/Jellyshare/Stream/0123456789abcdef0123456789abcdef/abc123?sig=x&via=1&subs=W10", "abc123")] // written by 0.2.2 - 0.2.5
    public void Parses_our_stream_addresses(string path, string expectedItem)
    {
        Assert.True(DirectRouter.TryParseStreamPath(path, out var friendId, out var item));
        Assert.Equal(Guid.Parse("0123456789abcdef0123456789abcdef"), friendId);
        Assert.Equal(expectedItem, item);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("C:\\Media\\Movies\\Film.mkv")]
    [InlineData("http://other.server/Videos/1/stream")]
    [InlineData("http://127.0.0.1:8096/Jellyshare/Stream/not-a-guid/abc")]
    public void Ignores_other_paths(string? path)
    {
        Assert.False(DirectRouter.TryParseStreamPath(path, out _, out _));
    }

    [Fact]
    public void Internal_stream_signature_is_per_item()
    {
        var friendId = Guid.NewGuid();
        var sig = StreamSigner.Sign("k", friendId, "item1");
        Assert.True(StreamSigner.Verify("k", friendId, "item1", sig));
        Assert.False(StreamSigner.Verify("k", friendId, "item2", sig));
    }
}
