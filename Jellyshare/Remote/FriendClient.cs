using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Sharing;

namespace Jellyfin.Plugin.Jellyshare.Remote;

/// <summary>
/// Talks to a friend's Jellyfin server over its normal HTTP API.
/// </summary>
public class FriendClient
{
    public const string HttpClientName = "Jellyshare";

    public const string StreamClientName = "JellyshareStream";

    /// <summary>For redirects away from the friend's server; only connects to public addresses.</summary>
    public const string RedirectClientName = "JellyshareRedirect";

    /// <summary>What Jellyshare calls itself when it logs in to a friend's server.</summary>
    public const string ClientName = "Jellyshare";

    private static readonly string ClientVersion = typeof(FriendClient).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    private const int PageSize = 1000;

    /// <summary>Pages of one list fetched at the same time; more would burden the friend's server.</summary>
    private const int PagesAtOnce = 3;

    // Far above any real library or answer, so a broken or hostile server can't fill memory.
    private const int MaxItems = 500_000;
    private const int MaxPages = 5_000;
    private const long MaxAnswerBytes = 4 * 1024 * 1024;
    private const long MaxPageBytes = 64 * 1024 * 1024;
    private const long MaxResharedBytes = 256 * 1024 * 1024;

    private const string NotJellyfin = "That address answered with a web page, not Jellyfin. Check the address, and whether something in front of it (such as Cloudflare Access) asks for a login.";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _httpClientFactory;

    public FriendClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// Logs in to a friend's server as the restricted user they made for you.
    /// Fills in <see cref="FriendServer.AccessToken"/> and <see cref="FriendServer.RemoteUserId"/>.
    /// </summary>
    public async Task LoginAsync(FriendServer friend, string password, CancellationToken cancellationToken)
    {
        using var request = NewRequest(HttpMethod.Post, friend, "Users/AuthenticateByName", token: null);
        request.Content = JsonContent.Create(new { Username = friend.Username, Pw = password });

        using var response = await Client().SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Their own wording is left out: it ends up on the settings page.
            throw new FriendServerException(response.StatusCode == HttpStatusCode.Unauthorized
                ? "The friend's server rejected that username or password."
                : $"The friend's server answered {(int)response.StatusCode} ({response.StatusCode}).");
        }

        AuthResult? auth;
        try
        {
            auth = await response.Content.ReadFromJsonAsync<AuthResult>(JsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new FriendServerException(NotJellyfin);
        }

        if (auth?.AccessToken is null || auth.User?.Id is null)
        {
            throw new FriendServerException("The friend's server sent an unexpected login response.");
        }

        friend.AccessToken = auth.AccessToken;
        friend.RemoteUserId = auth.User.Id;
    }

    /// <summary>
    /// Checks the read-only key a friend made for you, and whether apps may stream straight from
    /// them. The key itself also signs direct links, so there is nothing to register.
    /// </summary>
    public async Task CheckKeyAsync(FriendServer friend, CancellationToken cancellationToken)
    {
        if (!ShareKey.TryParse(friend.ShareKey, out var id, out var secret))
        {
            throw new FriendServerException("That isn't a Jellyshare key; they start with " + ShareKey.Prefix + ".");
        }

        using var request = NewRequest(HttpMethod.Get, friend, "Jellyshare/Shared", token: null);
        using var response = await Client().SendAsync(request, cancellationToken).ConfigureAwait(false);
        ThrowIfKeyRefused(response);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new FriendServerException("Their server doesn't take keys. They need the latest Jellyshare; check the address too.");
        }

        response.EnsureSuccessStatusCode();
        KeyStatusResult? status;
        try
        {
            status = await response.Content.ReadFromJsonAsync<KeyStatusResult>(JsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new FriendServerException(NotJellyfin);
        }

        var direct = status?.Direct ?? false;
        friend.PeerId = direct ? id.ToString("N") : string.Empty;
        friend.PeerSecret = direct ? secret : string.Empty;
        friend.AllowsReshare = status?.AllowReshare ?? false;
    }

    /// <summary>
    /// Registers with the friend's Jellyshare for direct links. Returns false if they don't run
    /// Jellyshare or don't allow direct links; the caller then relays through this server.
    /// </summary>
    public async Task<bool> RegisterPeerAsync(FriendServer friend, string serverId, string serverName, CancellationToken cancellationToken)
    {
        using var request = NewRequest(HttpMethod.Post, friend, "Jellyshare/Peer/Register", friend.AccessToken);
        request.Content = JsonContent.Create(new { ServerId = serverId, ServerName = serverName });

        using var response = await Client().SendAsync(request, cancellationToken).ConfigureAwait(false);
        ThrowIfTroubled(response);
        if (!response.IsSuccessStatusCode)
        {
            friend.PeerId = string.Empty;
            friend.PeerSecret = string.Empty;
            return false;
        }

        var result = await response.Content.ReadFromJsonAsync<RegisterResult>(JsonOptions, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(result?.PeerId) || string.IsNullOrEmpty(result.Secret))
        {
            return false;
        }

        friend.PeerId = result.PeerId;
        friend.PeerSecret = result.Secret;
        friend.AllowsReshare = result.AllowReshare;
        return true;
    }

    /// <summary>
    /// When removing a friend: drops our direct-link registration on their server and signs out,
    /// so the access token stops working. Best effort; failures are ignored.
    /// </summary>
    public async Task SignOffAsync(FriendServer friend, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(friend.AccessToken))
        {
            return;
        }

        try
        {
            if (!string.IsNullOrEmpty(friend.PeerId))
            {
                using var unregister = NewRequest(HttpMethod.Delete, friend, "Jellyshare/Peer/" + Uri.EscapeDataString(friend.PeerId), friend.AccessToken);
                using var _ = await Client().SendAsync(unregister, cancellationToken).ConfigureAwait(false);
            }

            using var logout = NewRequest(HttpMethod.Post, friend, "Sessions/Logout", friend.AccessToken);
            using var __ = await Client().SendAsync(logout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Their server is offline; the friend can sign out the device on their dashboard.
        }
    }

    /// <summary>
    /// Makes sure direct links to this friend work: checks an existing registration, and
    /// registers if there is none or it was revoked. Returns whether direct links are available.
    /// Throws if their server is only having trouble right now: that says nothing about the
    /// registration, and registering again would cut off anyone watching over the current one.
    /// </summary>
    public async Task<bool> EnsurePeerAsync(FriendServer friend, string serverId, string serverName, CancellationToken cancellationToken)
    {
        if (friend.UsesKey)
        {
            await CheckKeyAsync(friend, cancellationToken).ConfigureAwait(false);
            return DirectRouter.CanLinkDirectly(friend);
        }

        if (!string.IsNullOrEmpty(friend.PeerId))
        {
            using var request = NewRequest(HttpMethod.Get, friend, "Jellyshare/Peer/" + Uri.EscapeDataString(friend.PeerId), friend.AccessToken);
            using var response = await Client().SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var status = await response.Content.ReadFromJsonAsync<PeerStatusResult>(JsonOptions, cancellationToken).ConfigureAwait(false);
                friend.AllowsReshare = status?.AllowReshare ?? false;
                return true;
            }

            ThrowIfTroubled(response);
        }

        friend.AllowsReshare = false;
        return await RegisterPeerAsync(friend, serverId, serverName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Friends of friends: the items this friend passes on from their own friends.
    /// Returns null if they don't offer that to us (or don't run Jellyshare).
    /// </summary>
    public async Task<List<RemoteItem>?> GetResharedItemsAsync(FriendServer friend, string itemType, CancellationToken cancellationToken)
    {
        using var request = NewRequest(HttpMethod.Get, friend, (friend.UsesKey ? "Jellyshare/Shared/FriendsItems?type=" : "Jellyshare/Reshare/Items?type=") + itemType, friend.AccessToken);
        using var response = await Client(MaxResharedBytes).SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var result = await response.Content.ReadFromJsonAsync<ItemsResult>(JsonOptions, cancellationToken).ConfigureAwait(false);
        return Usable(result?.Items ?? new List<RemoteItem>());
    }

    /// <summary>
    /// Lists every item of one type (Movie, Series, Episode) the friend's user can see. The first
    /// page says how many there are; the rest are fetched a few at a time. With a key it is one
    /// short list, made by their Jellyshare.
    /// </summary>
    public async Task<List<RemoteItem>> GetItemsAsync(FriendServer friend, string itemType, CancellationToken cancellationToken)
    {
        if (friend.UsesKey)
        {
            using var request = NewRequest(HttpMethod.Get, friend, "Jellyshare/Shared/Items?type=" + itemType, token: null);
            using var response = await Client(MaxResharedBytes).SendAsync(request, cancellationToken).ConfigureAwait(false);
            ThrowIfKeyRefused(response);
            response.EnsureSuccessStatusCode();
            var shared = await response.Content.ReadFromJsonAsync<ItemsResult>(JsonOptions, cancellationToken).ConfigureAwait(false);
            return Usable(shared?.Items ?? new List<RemoteItem>());
        }

        var first = await GetPageAsync(friend, itemType, 0, PageSize, count: true, cancellationToken).ConfigureAwait(false);
        var firstItems = first.Items ?? new List<RemoteItem>();
        var starts = PageStarts(firstItems.Count, first.TotalRecordCount);

        var pages = new List<RemoteItem>?[starts.Count + 1];
        pages[0] = firstItems;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, starts.Count),
            new ParallelOptions { MaxDegreeOfParallelism = PagesAtOnce, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                var page = await GetPageAsync(friend, itemType, starts[i], firstItems.Count, count: false, token).ConfigureAwait(false);
                pages[i + 1] = page.Items;
            }).ConfigureAwait(false);

        return Usable(pages.SelectMany(p => p ?? new List<RemoteItem>()));
    }

    /// <summary>
    /// Where each page after the first starts. Steps by what the first page really held, in case
    /// their server gives fewer than asked for. Refuses numbers no real library has.
    /// </summary>
    public static List<int> PageStarts(int firstPageCount, int total)
    {
        var starts = new List<int>();
        if (firstPageCount <= 0 || total <= firstPageCount)
        {
            return starts;
        }

        if (total > MaxItems || total / firstPageCount > MaxPages)
        {
            throw new FriendServerException(string.Format(CultureInfo.InvariantCulture, "Their server says it has {0} items of one kind, more than Jellyshare imports.", total));
        }

        for (var start = firstPageCount; start < total; start += firstPageCount)
        {
            starts.Add(start);
        }

        return starts;
    }

    /// <summary>Drops entries without a Jellyfin id and ones listed twice (an item that moved between pages).</summary>
    public static List<RemoteItem> Usable(IEnumerable<RemoteItem?> items)
    {
        var seen = new HashSet<Guid>();
        return items.OfType<RemoteItem>().Where(i => Guid.TryParse(i.Id, out var id) && seen.Add(id)).ToList();
    }

    private async Task<ItemsResult> GetPageAsync(FriendServer friend, string itemType, int start, int limit, bool count, CancellationToken cancellationToken)
    {
        // Sorted all the way down, so no item falls between two pages. Counting is only needed once.
        var path = string.Format(
            CultureInfo.InvariantCulture,
            "Items?userId={0}&IncludeItemTypes={1}&Recursive=true&Fields=ProviderIds,Path&EnableImages=false&EnableUserData=false&SortBy=SeriesSortName,SortName,DateCreated&SortOrder=Ascending&StartIndex={2}&Limit={3}&EnableTotalRecordCount={4}",
            Uri.EscapeDataString(friend.RemoteUserId),
            itemType,
            start,
            limit,
            count ? "true" : "false");

        using var request = NewRequest(HttpMethod.Get, friend, path, friend.AccessToken);
        using var response = await Client(MaxPageBytes).SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new FriendServerException("Login expired or was revoked. Click Reconnect and enter the password again.");
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ItemsResult>(JsonOptions, cancellationToken).ConfigureAwait(false) ?? new ItemsResult();
    }

    /// <summary>
    /// Whether the friend's server answers at all (through their tunnel). Never throws for
    /// network problems. A Cloudflare error page (their server down behind the tunnel) counts as no.
    /// </summary>
    public async Task<bool> PingAsync(FriendServer friend, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            using var request = NewRequest(HttpMethod.Get, friend, "System/Info/Public", token: null);
            using var response = await Client().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    /// <summary>
    /// Opens the original file of a friend's item, passing through Range so seeking works.
    /// The caller disposes the response.
    ///
    /// For a friend-of-a-friend item, the friend answers with a redirect to the owner's server.
    /// It is followed here, without our login or Cloudflare Access headers, so the file comes
    /// straight from the owner and our credentials for the friend never reach the owner.
    /// </summary>
    public async Task<HttpResponseMessage> OpenStreamAsync(FriendServer friend, string remoteItemId, HttpMethod method, string? range, CancellationToken cancellationToken)
    {
        var path = string.Format(
            CultureInfo.InvariantCulture,
            friend.UsesKey ? "Jellyshare/Shared/Stream/{0}" : "Videos/{0}/stream?static=true&mediaSourceId={0}",
            Uri.EscapeDataString(remoteItemId));

        using var request = NewRequest(method, friend, path, friend.AccessToken);
        AddRange(request, range);
        var friendServer = request.RequestUri!;
        var current = friendServer;

        var response = await StreamClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        for (var hops = 0; hops < 3 && IsRedirect(response) && response.Headers.Location is { } location; hops++)
        {
            var next = new Uri(current, location);
            response.Dispose();
            if (!NetworkRules.IsSafeRedirect(friendServer, next))
            {
                throw new HttpRequestException("Their server redirected to an address Jellyshare won't fetch from: " + next.GetLeftPart(UriPartial.Authority));
            }

            using var follow = new HttpRequestMessage(method, next);
            AddRange(follow, range);
            var client = NetworkRules.IsSameServer(friendServer, next) ? StreamClient() : _httpClientFactory.CreateClient(RedirectClientName);
            response = await client.SendAsync(follow, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            current = next;
        }

        return response;
    }

    private static bool IsRedirect(HttpResponseMessage response) =>
        (int)response.StatusCode is 301 or 302 or 303 or 307 or 308;

    private static void AddRange(HttpRequestMessage request, string? range)
    {
        if (!string.IsNullOrEmpty(range))
        {
            request.Headers.TryAddWithoutValidation("Range", range);
        }
    }

    /// <summary>Fails for a server or tunnel error (5xx), as an unreachable server would.</summary>
    private static void ThrowIfTroubled(HttpResponseMessage response)
    {
        if ((int)response.StatusCode >= 500)
        {
            response.EnsureSuccessStatusCode();
        }
    }

    private static void ThrowIfKeyRefused(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new FriendServerException("Their server refused the key: it was revoked, or part of it is missing. Ask them for a new one.");
        }
    }

    /// <summary>For API calls. An answer over <paramref name="maxBytes"/>, once unpacked, is refused.</summary>
    private HttpClient Client(long maxBytes = MaxAnswerBytes)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        client.MaxResponseContentBufferSize = maxBytes;
        return client;
    }

    /// <summary>Doesn't follow redirects by itself; see <see cref="OpenStreamAsync"/>.</summary>
    private HttpClient StreamClient() => _httpClientFactory.CreateClient(StreamClientName);

    private static HttpRequestMessage NewRequest(HttpMethod method, FriendServer friend, string path, string? token)
    {
        var request = new HttpRequestMessage(method, friend.Url.TrimEnd('/') + "/" + path);

        var auth = $"MediaBrowser Client=\"{ClientName}\", Device=\"Jellyshare plugin\", DeviceId=\"jellyshare-{friend.Id:N}\", Version=\"{ClientVersion}\"";
        if (!string.IsNullOrEmpty(token))
        {
            auth += $", Token=\"{token}\"";
        }

        request.Headers.TryAddWithoutValidation("Authorization", auth);
        if (friend.UsesKey && path.StartsWith("Jellyshare/Shared", StringComparison.Ordinal))
        {
            request.Headers.TryAddWithoutValidation(ShareKey.HeaderName, friend.ShareKey);
        }

        // Optional Cloudflare Access service token, for tunnels protected by Access.
        if (!string.IsNullOrEmpty(friend.CfAccessClientId))
        {
            request.Headers.TryAddWithoutValidation("CF-Access-Client-Id", friend.CfAccessClientId);
            request.Headers.TryAddWithoutValidation("CF-Access-Client-Secret", friend.CfAccessClientSecret);
        }

        return request;
    }

    private sealed class AuthResult
    {
        public string? AccessToken { get; set; }

        public AuthUser? User { get; set; }
    }

    private sealed class AuthUser
    {
        public string? Id { get; set; }
    }

    private sealed class RegisterResult
    {
        public string? PeerId { get; set; }

        public string? Secret { get; set; }

        public bool AllowReshare { get; set; }
    }

    private sealed class KeyStatusResult
    {
        public bool Direct { get; set; }

        public bool AllowReshare { get; set; }
    }

    private sealed class PeerStatusResult
    {
        public bool AllowReshare { get; set; }
    }

    private sealed class ItemsResult
    {
        public List<RemoteItem>? Items { get; set; }

        public int TotalRecordCount { get; set; }
    }
}

public class RemoteItem
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public int? ProductionYear { get; set; }

    public string? Path { get; set; }

    /// <summary>Gets or sets "FileSystem", or "Virtual" for missing episodes the friend's server lists but doesn't have.</summary>
    public string? LocationType { get; set; }

    // Episodes only.
    public string? SeriesId { get; set; }

    public string? SeriesName { get; set; }

    /// <summary>Gets or sets the season number.</summary>
    public int? ParentIndexNumber { get; set; }

    /// <summary>Gets or sets the episode number.</summary>
    public int? IndexNumber { get; set; }

    /// <summary>Gets or sets the last episode number of a multi-episode file (E01-E02).</summary>
    public int? IndexNumberEnd { get; set; }

    [JsonPropertyName("ProviderIds")]
    public Dictionary<string, string>? ProviderIds { get; set; }

    public string? GetProviderId(string key)
    {
        if (ProviderIds is null)
        {
            return null;
        }

        foreach (var pair in ProviderIds)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                return pair.Value;
            }
        }

        return null;
    }
}

public class FriendServerException : Exception
{
    public FriendServerException(string message)
        : base(message)
    {
    }
}
