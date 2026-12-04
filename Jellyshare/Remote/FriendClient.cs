using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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

    private static readonly string ClientVersion = typeof(FriendClient).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    private const int PageSize = 1000;

    /// <summary>Far above any real subtitle file.</summary>
    private const int MaxSubtitleBytes = 10 * 1024 * 1024;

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
    /// Uses an invite code's token on the friend's server, which creates the user they share with
    /// you. Returns that user's name and one-time password, and their server's name.
    /// </summary>
    public async Task<(string UserName, string Password, string ServerName)> RedeemInviteAsync(FriendServer friend, string token, string ourServerName, CancellationToken cancellationToken)
    {
        using var request = NewRequest(HttpMethod.Post, friend, "Jellyshare/Invite/Redeem", token: null);
        request.Content = JsonContent.Create(new { Token = token, ServerName = ourServerName });

        using var response = await Client().SendAsync(request, cancellationToken).ConfigureAwait(false);
        // Their answer's text is never shown as is: it comes from another server.
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new FriendServerException("Their server didn't accept this code. It may have been used already, cancelled or expired (codes last 7 days), or their Jellyshare may need updating.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new FriendServerException($"Their server answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        var result = await response.Content.ReadFromJsonAsync<RedeemResult>(JsonOptions, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(result?.UserName) || string.IsNullOrEmpty(result.Password))
        {
            throw new FriendServerException("Their server sent an unexpected answer to the invite code.");
        }

        return (result.UserName, result.Password, result.ServerName ?? string.Empty);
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
    /// Movies and episodes come with their streams, to find separate subtitle files.
    /// </summary>
    public async Task<List<RemoteItem>> GetItemsAsync(FriendServer friend, string itemType, CancellationToken cancellationToken)
    {
        var fields = itemType == "Series" ? "ProviderIds,Path" : "ProviderIds,Path,MediaStreams";
        var all = new List<RemoteItem>();
        var start = 0;
        while (true)
        {
            var path = string.Format(
                CultureInfo.InvariantCulture,
                "Items?userId={0}&IncludeItemTypes={1}&Recursive=true&Fields={2}&EnableImages=false&EnableUserData=false&StartIndex={3}&Limit={4}",
                Uri.EscapeDataString(friend.RemoteUserId),
                itemType,
                fields,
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
    /// Downloads one of a friend's separate subtitle files, in its own format.
    /// For a friend-of-a-friend item, the friend serves the copy they keep of the owner's file.
    /// </summary>
    public async Task<byte[]> DownloadSubtitleAsync(FriendServer friend, string remoteItemId, int index, string extension, bool viaFriend, CancellationToken cancellationToken)
    {
        var id = Uri.EscapeDataString(remoteItemId);
        var path = viaFriend
            ? string.Format(CultureInfo.InvariantCulture, "Jellyshare/Reshare/Subtitles/{0}/{1}", id, index)
            : string.Format(CultureInfo.InvariantCulture, "Videos/{0}/{0}/Subtitles/{1}/Stream.{2}", id, index, extension);

        using var request = NewRequest(HttpMethod.Get, friend, path, friend.AccessToken);
        using var response = await Client().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxSubtitleBytes)
        {
            throw new HttpRequestException("Subtitle file too large.");
        }

        // Read with a limit: a broken or hostile server can't fill memory.
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var copy = new System.IO.MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (copy.Length + read > MaxSubtitleBytes)
            {
                throw new HttpRequestException("Subtitle file too large.");
            }

            copy.Write(buffer, 0, read);
        }

        return copy.ToArray();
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
            if (!Sharing.NetworkRules.IsSafeRedirect(request.RequestUri!, next))
            {
                throw new HttpRequestException("Their server redirected to an address Jellyshare won't fetch from: " + next.GetLeftPart(UriPartial.Authority));
            }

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

    private sealed class RedeemResult
    {
        public string? UserName { get; set; }

        public string? Password { get; set; }

        public string? ServerName { get; set; }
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

    /// <summary>Gets or sets the item's streams (movies and episodes). Only separate subtitle files are used.</summary>
    public List<RemoteStream>? MediaStreams { get; set; }

    /// <summary>Separate text subtitle files Jellyshare can copy (not ones inside the video, not image subtitles).</summary>
    public List<RemoteStream> ExternalSubtitles() =>
        MediaStreams?.Where(s => s.IsExternal
                && string.Equals(s.Type, "Subtitle", StringComparison.OrdinalIgnoreCase)
                && RemoteStream.SidecarExtension(s.Codec) is not null)
            .ToList()
        ?? new List<RemoteStream>();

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

/// <summary>One stream of a friend's item, as their server lists it.</summary>
public class RemoteStream
{
    public string? Type { get; set; }

    public int Index { get; set; }

    public string? Codec { get; set; }

    public string? Language { get; set; }

    public string? Title { get; set; }

    public bool IsExternal { get; set; }

    public bool IsDefault { get; set; }

    public bool IsForced { get; set; }

    public bool IsHearingImpaired { get; set; }

    /// <summary>
    /// The file extension for a text subtitle format Jellyshare copies as is, or null for
    /// formats it skips (image subtitles such as .sup and .sub/.idx).
    /// </summary>
    public static string? SidecarExtension(string? codec) => codec?.ToLowerInvariant() switch
    {
        "srt" or "subrip" => "srt",
        "ass" => "ass",
        "ssa" => "ssa",
        "vtt" or "webvtt" => "vtt",
        _ => null,
    };
}

public class FriendServerException : Exception
{
    public FriendServerException(string message)
        : base(message)
    {
    }
}
