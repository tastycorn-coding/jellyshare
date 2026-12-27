using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyshare.Tests;

/// <summary>What this server believes and accepts from a friend's server.</summary>
public class FriendClientTests
{
    private static readonly FriendServer Alice = new()
    {
        Name = "Alice",
        Url = "https://alice.example.com",
        AccessToken = "t",
        RemoteUserId = "u",
        PeerId = "p",
        PeerSecret = "s",
    };

    /// <summary>Answers requests from a function instead of the network.</summary>
    private sealed class Server : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;

        public Server(Func<HttpRequestMessage, HttpResponseMessage> answer) => _answer = answer;

        public List<string> Asked { get; } = new();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Asked)
            {
                Asked.Add(request.Method + " " + request.RequestUri!.PathAndQuery);
            }

            var response = _answer(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Id(int n) => new Guid(n, 0, 0, new byte[8]).ToString("N");

    private static int Query(HttpRequestMessage request, string name) =>
        int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)[name]!, System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(1000)] // as asked
    [InlineData(400)] // their server gives fewer at a time
    public async Task Every_page_of_a_long_list_arrives_in_order(int most)
    {
        const int Total = 4321;
        var server = new Server(r =>
        {
            var start = Query(r, "StartIndex");
            var ids = Enumerable.Range(start, Math.Clamp(Total - start, 0, Math.Min(most, Query(r, "Limit")))).Select(n => "{\"Id\":\"" + Id(n) + "\"}");
            return Json("{\"Items\":[" + string.Join(',', ids) + "],\"TotalRecordCount\":" + Total + "}");
        });

        var items = await new FriendClient(server).GetItemsAsync(Alice, "Movie", CancellationToken.None);

        Assert.Equal(Enumerable.Range(0, Total).Select(Id), items.Select(i => i.Id));
        Assert.Single(server.Asked, a => a.Contains("EnableTotalRecordCount=true", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Asked, a => a.Contains("MediaStreams", StringComparison.Ordinal));
    }

    [Fact]
    public void Nonsense_entries_and_repeats_are_dropped()
    {
        var items = FriendClient.Usable(new[] { new RemoteItem { Id = Id(1) }, null, new RemoteItem { Id = "../../x" }, new RemoteItem { Id = null! }, new RemoteItem { Id = Id(1) } });
        Assert.Equal(Id(1), Assert.Single(items).Id);
    }

    [Theory]
    [InlineData(1000, int.MaxValue)]
    [InlineData(1, 400_000)]
    public void A_library_no_one_has_is_refused(int firstPage, int total)
    {
        Assert.Throws<FriendServerException>(() => FriendClient.PageStarts(firstPage, total));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 50)]
    [InlineData(50, 50)]
    public void One_page_is_enough_for_a_short_list(int firstPage, int total)
    {
        Assert.Empty(FriendClient.PageStarts(firstPage, total));
    }

    [Fact]
    public async Task A_server_having_trouble_keeps_its_registration()
    {
        var friend = new FriendServer { Url = "https://alice.example.com", AccessToken = "t", PeerId = "p", PeerSecret = "s" };
        var server = new Server(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));

        await Assert.ThrowsAsync<HttpRequestException>(() => new FriendClient(server).EnsurePeerAsync(friend, "id", "name", CancellationToken.None));

        Assert.Equal("p", friend.PeerId);
        Assert.Equal("s", friend.PeerSecret);
        Assert.Single(server.Asked); // didn't register again
    }

    [Fact]
    public async Task A_revoked_registration_is_replaced()
    {
        var friend = new FriendServer { Url = "https://alice.example.com", AccessToken = "t", PeerId = "p", PeerSecret = "s" };
        var server = new Server(r => r.Method == HttpMethod.Get ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json("{\"PeerId\":\"p2\",\"Secret\":\"s2\"}"));

        Assert.True(await new FriendClient(server).EnsurePeerAsync(friend, "id", "name", CancellationToken.None));
        Assert.Equal("p2", friend.PeerId);
    }

    [Fact]
    public async Task A_login_page_instead_of_jellyfin_is_explained()
    {
        var server = new Server(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Sign in</html>") });
        await Assert.ThrowsAsync<FriendServerException>(() => new FriendClient(server).LoginAsync(new FriendServer { Url = "https://a.example.com" }, "pw", CancellationToken.None));
    }

    [Fact]
    public async Task A_redirect_elsewhere_gets_no_login_and_relative_ones_follow_the_last_server()
    {
        var withLogin = new List<string>();
        var server = new Server(r =>
        {
            if (r.Headers.Contains("Authorization"))
            {
                withLogin.Add(r.RequestUri!.Host);
            }

            HttpResponseMessage To(string where) => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(where, UriKind.RelativeOrAbsolute) } };
            return r.RequestUri!.Host == "alice.example.com" ? To("https://owner.example.org/a")
                : r.RequestUri.AbsolutePath == "/a" ? To("/b")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("video") };
        });

        using var response = await new FriendClient(server).OpenStreamAsync(Alice, Id(1), HttpMethod.Get, "bytes=0-", CancellationToken.None);

        Assert.Equal("https://owner.example.org/b", response.RequestMessage!.RequestUri!.ToString());
        Assert.Equal(new[] { "alice.example.com" }, withLogin);
    }

    // ---------------------------------------------------------------- relaying

    private static async Task<HttpResponse> Relay(HttpResponseMessage answer)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var proxy = new FriendStreamProxy(new FriendClient(new Server(_ => answer)), NullLogger<FriendStreamProxy>.Instance);
        await proxy.ProxyAsync(context, Alice, Id(1), CancellationToken.None);
        return context.Response;
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 502)] // about our login, not the app's
    [InlineData(HttpStatusCode.Forbidden, 502)]
    [InlineData(HttpStatusCode.Redirect, 502)] // still redirecting after a few hops
    [InlineData(HttpStatusCode.NotFound, 404)]
    [InlineData(HttpStatusCode.Gone, 404)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable, 416)]
    public async Task Errors_are_relayed_without_a_body_or_its_length(HttpStatusCode theirs, int ours)
    {
        var response = await Relay(new HttpResponseMessage(theirs) { Content = new StringContent("their error page") });

        Assert.Equal(ours, response.StatusCode);
        Assert.Null(response.ContentLength);
        Assert.Equal(0, response.Body.Length);
    }

    [Fact]
    public async Task A_file_is_relayed_whole()
    {
        var response = await Relay(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[5000]) });
        Assert.Equal(206, response.StatusCode);
        Assert.Equal(5000, response.ContentLength);
        Assert.Equal(5000, response.Body.Length);
    }

    // ---------------------------------------------------------------- real connections

    private static IHttpClientFactory RealClients()
    {
        var services = new ServiceCollection();
        new ServiceRegistrator().RegisterServices(services, null!);
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
    }

    [Fact]
    public async Task A_public_looking_name_that_leads_home_is_not_connected_to()
    {
        // "localhost" stands in for a name a hostile server set up to point into your network.
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            RealClients().CreateClient(FriendClient.RedirectClientName).GetAsync("https://localhost:1/"));
        Assert.Contains("public address", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lists_come_compressed_and_the_size_limit_counts_what_they_unpack_to()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var asked = string.Empty;
        var serving = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync();
            var stream = connection.GetStream();
            var buffer = new byte[8192];
            asked = Encoding.ASCII.GetString(buffer, 0, await stream.ReadAsync(buffer));
            using var packed = new MemoryStream();
            await using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            {
                await gzip.WriteAsync(new byte[20 * 1024 * 1024]); // 20 MB of zeros packs to almost nothing
            }

            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: " + packed.Length + "\r\n\r\n"));
            await stream.WriteAsync(packed.ToArray());
        });

        var friend = new FriendServer { Url = "http://127.0.0.1:" + port };
        await Assert.ThrowsAsync<HttpRequestException>(() => new FriendClient(RealClients()).LoginAsync(friend, "pw", CancellationToken.None));
        await serving;
        Assert.Contains("Accept-Encoding: gzip", asked, StringComparison.Ordinal);
    }
}
