using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Configuration;

namespace Jellyfin.Plugin.Jellyshare.Remote;

/// <summary>
/// Talks to a friend's Jellyfin server over its normal HTTP API.
/// </summary>
public class FriendClient
{
    public const string HttpClientName = "Jellyshare";

    public const string StreamClientName = "JellyshareStream";

    private const string ClientVersion = "0.1.0";
    private const int PageSize = 1000;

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
            throw new FriendServerException(response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "The friend's server rejected that username or password."
                : $"The friend's server answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        var auth = await response.Content.ReadFromJsonAsync<AuthResult>(JsonOptions, cancellationToken).ConfigureAwait(false);
        if (auth?.AccessToken is null || auth.User?.Id is null)
        {
            throw new FriendServerException("The friend's server sent an unexpected login response.");
        }

        friend.AccessToken = auth.AccessToken;
        friend.RemoteUserId = auth.User.Id;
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
    /// </summary>
    public async Task<bool> EnsurePeerAsync(FriendServer friend, string serverId, string serverName, CancellationToken cancellationToken)
    {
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
        using var request = NewRequest(HttpMethod.Get, friend, "Jellyshare/Reshare/Items?type=" + itemType, friend.AccessToken);
        using var response = await Client().SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var result = await response.Content.ReadFromJsonAsync<ItemsResult>(JsonOptions, cancellationToken).ConfigureAwait(false);
        return result?.Items ?? new List<RemoteItem>();
    }

    /// <summary>
    /// Lists every item of one type (Movie, Series, Episode) the friend's user can see.
    /// </summary>
    public async Task<List<RemoteItem>> GetItemsAsync(FriendServer friend, string itemType, CancellationToken cancellationToken)
    {
        var all = new List<RemoteItem>();
        var start = 0;
        while (true)
        {
            var path = string.Format(
                CultureInfo.InvariantCulture,
                "Items?userId={0}&IncludeItemTypes={1}&Recursive=true&Fields=ProviderIds,Path&EnableImages=false&EnableUserData=false&StartIndex={2}&Limit={3}",
                Uri.EscapeDataString(friend.RemoteUserId),
                itemType,
                start,
                PageSize);

            using var request = NewRequest(HttpMethod.Get, friend, path, friend.AccessToken);
            using var response = await Client().SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                throw new FriendServerException("Login expired or was revoked. Click Reconnect and enter the password again.");
            }

            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<ItemsResult>(JsonOptions, cancellationToken).ConfigureAwait(false);
            if (page?.Items is null || page.Items.Count == 0)
            {
                break;
            }

            all.AddRange(page.Items);
            start += page.Items.Count;
            if (start >= page.TotalRecordCount)
            {
                break;
            }
        }

        return all;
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
            "Videos/{0}/stream?static=true&mediaSourceId={0}",
            Uri.EscapeDataString(remoteItemId));

        using var request = NewRequest(method, friend, path, friend.AccessToken);
        AddRange(request, range);

        var response = await StreamClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        for (var hops = 0; hops < 3 && IsRedirect(response) && response.Headers.Location is { } location; hops++)
        {
            var next = location.IsAbsoluteUri ? location : new Uri(request.RequestUri!, location);
            response.Dispose();

            using var follow = new HttpRequestMessage(method, next);
            AddRange(follow, range);
            response = await StreamClient().SendAsync(follow, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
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

    private HttpClient Client() => _httpClientFactory.CreateClient(HttpClientName);

    /// <summary>Doesn't follow redirects by itself; see <see cref="OpenStreamAsync"/>.</summary>
    private HttpClient StreamClient() => _httpClientFactory.CreateClient(StreamClientName);

    private static HttpRequestMessage NewRequest(HttpMethod method, FriendServer friend, string path, string? token)
    {
        var request = new HttpRequestMessage(method, friend.Url.TrimEnd('/') + "/" + path);

        var auth = $"MediaBrowser Client=\"Jellyshare\", Device=\"Jellyshare plugin\", DeviceId=\"jellyshare-{friend.Id:N}\", Version=\"{ClientVersion}\"";
        if (!string.IsNullOrEmpty(token))
        {
            auth += $", Token=\"{token}\"";
        }

        request.Headers.TryAddWithoutValidation("Authorization", auth);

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
