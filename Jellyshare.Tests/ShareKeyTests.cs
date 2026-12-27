using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Xunit;

namespace Jellyshare.Tests;

/// <summary>The read-only key each friend gets.</summary>
public class ShareKeyTests
{
    private static SharePeer NewPeer() => new() { ServerName = "Alice", Secret = ShareKey.NewSecret() };

    [Fact]
    public void A_key_opens_the_share_it_was_made_for()
    {
        var alice = NewPeer();
        var key = ShareKey.Format(alice.Id, alice.Secret);

        Assert.StartsWith("jsk_", key, StringComparison.Ordinal);
        Assert.Same(alice, ShareKey.Find(" " + key + "\n", new[] { NewPeer(), alice })); // pasted with spaces
    }

    [Fact]
    public void A_revoked_changed_or_borrowed_key_opens_nothing()
    {
        var alice = NewPeer();
        var bob = NewPeer();
        var key = ShareKey.Format(alice.Id, alice.Secret);

        Assert.Null(ShareKey.Find(key, new[] { bob })); // revoked
        Assert.Null(ShareKey.Find(ShareKey.Format(alice.Id, bob.Secret), new[] { alice, bob }));
        Assert.Null(ShareKey.Find(ShareKey.Format(Guid.Empty, alice.Secret), new[] { alice }));

        // The registration of a friend who logs in as a user can't be turned into a key.
        var user = new SharePeer { UserId = Guid.NewGuid(), Secret = ShareKey.NewSecret() };
        Assert.Null(ShareKey.Find(ShareKey.Format(user.Id, user.Secret), new[] { user }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("jsk_")]
    [InlineData("jsk_AAAA")]
    [InlineData("jsk_!!!!")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void Anything_else_is_not_a_key(string? text)
    {
        Assert.False(ShareKey.TryParse(text, out _, out _));
        Assert.Null(ShareKey.Find(text, new[] { NewPeer(), new SharePeer() }));
    }

    [Fact]
    public void A_cut_off_or_overlong_key_is_not_a_key()
    {
        var key = ShareKey.Format(Guid.NewGuid(), ShareKey.NewSecret());
        Assert.False(ShareKey.TryParse(key[..^4], out _, out _));
        Assert.False(ShareKey.TryParse(key + "AAAA", out _, out _));
        Assert.False(ShareKey.TryParse(key + new string('A', 100_000), out _, out _));
    }

    [Fact]
    public void Jellyfins_own_api_keys_are_recognised()
    {
        Assert.True(ShareKey.LooksLikeJellyfinApiKey(" 0123456789abcdef0123456789abcdef "));
        Assert.False(ShareKey.LooksLikeJellyfinApiKey(ShareKey.Format(Guid.NewGuid(), ShareKey.NewSecret())));
    }

    [Fact]
    public void Your_own_scripts_with_a_jellyfin_api_key_are_not_mistaken_for_a_friend()
    {
        static ClaimsPrincipal Caller(Guid user, string client) =>
            new(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", user.ToString("N")), new Claim("Jellyfin-Client", client) }));

        var userPeer = new SharePeer { UserId = Guid.NewGuid() };
        var peers = new[] { NewPeer(), userPeer };

        Assert.False(ReshareRules.IsFriend(Caller(Guid.Empty, "backup script"), peers)); // Jellyfin gives API keys an empty user
        Assert.False(ReshareRules.IsFriend(Caller(Guid.NewGuid(), "Jellyfin Web"), peers));
        Assert.True(ReshareRules.IsFriend(Caller(userPeer.UserId, "Jellyfin Web"), peers));
        Assert.True(ReshareRules.IsFriend(Caller(Guid.NewGuid(), "Jellyshare"), peers));
    }

    // ---------------------------------------------------------------- using one

    private sealed class Server : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;

        public Server(Func<HttpRequestMessage, HttpResponseMessage> answer) => _answer = answer;

        public List<(string Address, string? Key, string? Login)> Asked { get; } = new();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
            Asked.Add((request.RequestUri!.ToString(), Header(ShareKey.HeaderName), Header("Authorization")));
            var response = _answer(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static FriendServer Friend(SharePeer peer) => new() { Url = "https://alice.example.com", ShareKey = ShareKey.Format(peer.Id, peer.Secret) };

    [Fact]
    public async Task A_key_sets_up_direct_links_the_owner_accepts()
    {
        var alice = NewPeer();
        var friend = Friend(alice);
        await new FriendClient(new Server(_ => Json("{\"Direct\":true,\"AllowReshare\":true}"))).CheckKeyAsync(friend, CancellationToken.None);

        Assert.True(DirectRouter.CanLinkDirectly(friend));
        Assert.True(friend.AllowsReshare);

        var now = DateTimeOffset.UtcNow;
        var item = Guid.NewGuid().ToString("N");
        var link = new Uri(DirectLinks.Create(friend, item, now));
        var sig = System.Web.HttpUtility.ParseQueryString(link.Query)["sig"];
        Assert.StartsWith($"/Jellyshare/Direct/{alice.Id:N}/{item}", link.AbsolutePath, StringComparison.Ordinal);
        Assert.True(DirectLinks.SignatureMatches(alice.Secret, alice.Id.ToString("N"), item, now.ToUnixTimeSeconds(), sig, false));
        Assert.DoesNotContain(friend.ShareKey, link.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(alice.Secret, link.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Video_relays_when_the_owner_has_direct_links_off()
    {
        var friend = Friend(NewPeer());
        await new FriendClient(new Server(_ => Json("{\"Direct\":false}"))).CheckKeyAsync(friend, CancellationToken.None);
        Assert.False(DirectRouter.CanLinkDirectly(friend));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "revoked")]
    [InlineData(HttpStatusCode.NotFound, "latest Jellyshare")]
    public async Task A_key_that_does_not_work_is_explained(HttpStatusCode status, string part)
    {
        var client = new FriendClient(new Server(_ => new HttpResponseMessage(status)));
        var ex = await Assert.ThrowsAsync<FriendServerException>(() => client.CheckKeyAsync(Friend(NewPeer()), CancellationToken.None));
        Assert.Contains(part, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_is_sent_only_to_jellyshares_own_addresses_and_never_passed_on()
    {
        var friend = Friend(NewPeer());
        var id = Guid.NewGuid().ToString("N");
        var server = new Server(r => r.RequestUri!.Host != "alice.example.com" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("video") }
            : r.RequestUri.AbsolutePath.Contains("/Stream/", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://owner.example.org/file") } }
            : Json("{\"Items\":[{\"Id\":\"" + id + "\",\"Name\":\"Film\"}]}"));
        var client = new FriendClient(server);

        Assert.Equal(id, Assert.Single(await client.GetItemsAsync(friend, "Movie", CancellationToken.None)).Id);
        Assert.Equal(id, Assert.Single((await client.GetResharedItemsAsync(friend, "Movie", CancellationToken.None))!).Id);
        await client.PingAsync(friend, TimeSpan.FromSeconds(5), CancellationToken.None);
        (await client.OpenStreamAsync(friend, id, HttpMethod.Get, null, CancellationToken.None)).Dispose();
        await client.SignOffAsync(friend, CancellationToken.None);

        Assert.Equal(
            new[] { "/Jellyshare/Shared/Items", "/Jellyshare/Shared/FriendsItems", "/System/Info/Public", "/Jellyshare/Shared/Stream/" + id, "/file" },
            server.Asked.Select(a => new Uri(a.Address).AbsolutePath));
        Assert.Equal(new[] { friend.ShareKey, friend.ShareKey, null, friend.ShareKey, null }, server.Asked.Select(a => a.Key));
        Assert.All(server.Asked, a => Assert.DoesNotContain("Token=", a.Login ?? string.Empty, StringComparison.Ordinal));
        Assert.All(server.Asked, a => Assert.DoesNotContain("jsk_", a.Address, StringComparison.Ordinal));
    }
}
