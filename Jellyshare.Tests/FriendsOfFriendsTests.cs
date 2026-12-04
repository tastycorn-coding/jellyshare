using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Jellyfin.Plugin.Jellyshare.Sync;
using Xunit;

namespace Jellyshare.Tests;

public class FriendsOfFriendsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 20, 0, 0, TimeSpan.Zero);

    private static RemoteItem Movie(string id, string tmdb) => new()
    {
        Id = id,
        Name = "Film " + tmdb,
        ProductionYear = 2000,
        LocationType = "FileSystem",
        ProviderIds = new Dictionary<string, string> { ["Tmdb"] = tmdb },
    };

    [Fact]
    public void Passed_on_link_is_marked_and_signed_differently()
    {
        var owner = new FriendServer { Url = "https://owner.example.com", PeerId = "peer", PeerSecret = "s" };
        var normal = DirectLinks.Create(owner, "item", Now);
        var passedOn = DirectLinks.Create(owner, "item", Now, reshare: true);

        Assert.DoesNotContain("r=1", normal);
        Assert.Contains("&r=1&", passedOn);

        var t = Now.ToUnixTimeSeconds();
        var sig = passedOn[(passedOn.IndexOf("sig=", StringComparison.Ordinal) + 4)..];

        // Dropping r=1 from a passed-on link must not turn it into a normal link (the owner's
        // "let them pass it on" switch can't be bypassed by editing the address).
        Assert.True(DirectLinks.SignatureMatches("s", "peer", "item", t, sig, reshare: true));
        Assert.False(DirectLinks.SignatureMatches("s", "peer", "item", t, sig, reshare: false));
    }

    [Fact]
    public void Direct_friends_win_over_friends_of_friends_whatever_the_list_order()
    {
        var alice = new FriendServer { Name = "Alice" }; // first in the list, passes on Carol's film
        var bob = new FriendServer { Name = "Bob" };     // second, has the same film himself
        var claimed = new HashSet<string>();
        var alicePlan = new Dictionary<string, MovieSource>();
        var bobPlan = new Dictionary<string, MovieSource>();

        // Pass 1: direct friends.
        SyncPlanner.PlanMovies(Array.Empty<RemoteItem>(), claimed, alicePlan, out _);
        SyncPlanner.PlanMovies(new[] { Movie("b1", "100") }, claimed, bobPlan, out _);

        // Pass 2: what friends pass on.
        SyncPlanner.PlanMovies(new[] { Movie("c1", "100"), Movie("c2", "200") }, claimed, alicePlan, out var dups, viaFriend: true);

        Assert.Equal(1, dups);
        Assert.Equal("b1", bobPlan.Values.Single().ItemId);
        Assert.False(bobPlan.Values.Single().ViaFriend);
        Assert.Equal("c2", alicePlan.Values.Single().ItemId);
        Assert.True(alicePlan.Values.Single().ViaFriend);
    }

    [Fact]
    public void Passed_on_items_are_marked_in_the_strm_and_still_parse()
    {
        var friend = new FriendServer();
        var url = SyncPlanner.StrmUrl("http://127.0.0.1:8096", friend, "abc", "secret", viaFriend: true);

        Assert.Contains(ReshareRules.ViaFriendFlag, url);
        Assert.True(DirectRouter.TryParseStreamPath(url, out var id, out var item));
        Assert.Equal(friend.Id, id);
        Assert.Equal("abc", item);

        Assert.DoesNotContain(ReshareRules.ViaFriendFlag, SyncPlanner.StrmUrl("http://127.0.0.1:8096", friend, "abc", "secret"));
    }
}
