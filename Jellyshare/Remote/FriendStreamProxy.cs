using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Remote;

/// <summary>
/// Relays a friend's file to whoever asked, passing Range through so seeking works.
/// Used when a video can't go straight from the friend to the app.
/// </summary>
public class FriendStreamProxy
{
    /// <summary>Large copies keep CPU per byte low on high-bitrate (4K) streams.</summary>
    private const int CopyBufferSize = 1024 * 1024;

    private static readonly string[] PassThroughHeaders = { "Content-Range", "Accept-Ranges", "ETag", "Last-Modified" };

    private readonly FriendClient _friendClient;
    private readonly ILogger<FriendStreamProxy> _logger;

    public FriendStreamProxy(FriendClient friendClient, ILogger<FriendStreamProxy> logger)
    {
        _friendClient = friendClient;
        _logger = logger;
    }

    public async Task ProxyAsync(HttpContext context, FriendServer friend, string remoteItemId, CancellationToken cancellationToken)
    {
        var method = HttpMethods.IsHead(context.Request.Method) ? HttpMethod.Head : HttpMethod.Get;
        HttpResponseMessage upstream;
        try
        {
            upstream = await _friendClient.OpenStreamAsync(friend, remoteItemId, method, context.Request.Headers.Range.ToString(), cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Jellyshare: {Friend} is unreachable", friend.Name);
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        using (upstream)
        {
            var response = context.Response;
            response.StatusCode = (int)upstream.StatusCode;
            foreach (var name in PassThroughHeaders)
            {
                if (upstream.Headers.TryGetValues(name, out var values) || upstream.Content.Headers.TryGetValues(name, out values))
                {
                    response.Headers[name] = values.ToArray();
                }
            }

            // Served from this server's address: only video or audio types, never something a
            // browser would run (a friend's server could otherwise label a "video" as a web page).
            response.ContentType = RelayContentTypes.Safe(upstream.Content.Headers.ContentType?.MediaType);
            response.Headers["X-Content-Type-Options"] = "nosniff";

            if (upstream.Content.Headers.ContentLength is long length)
            {
                response.ContentLength = length;
            }

            if (method == HttpMethod.Head || !upstream.IsSuccessStatusCode)
            {
                return;
            }

            await using var body = await upstream.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await body.CopyToAsync(response.Body, CopyBufferSize, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Player stopped or seeked; normal.
            }
        }
    }
}

/// <summary>Content types a relayed file may be served as.</summary>
public static class RelayContentTypes
{
    public static string Safe(string? mediaType) =>
        mediaType is not null
        && (mediaType.StartsWith("video/", System.StringComparison.OrdinalIgnoreCase) || mediaType.StartsWith("audio/", System.StringComparison.OrdinalIgnoreCase))
            ? mediaType
            : "application/octet-stream";
}

/// <summary>An action result that relays a friend's file.</summary>
public class FriendStreamResult : IActionResult
{
    private readonly FriendStreamProxy _proxy;
    private readonly FriendServer _friend;
    private readonly string _remoteItemId;

    public FriendStreamResult(FriendStreamProxy proxy, FriendServer friend, string remoteItemId)
    {
        _proxy = proxy;
        _friend = friend;
        _remoteItemId = remoteItemId;
    }

    public Task ExecuteResultAsync(ActionContext context) =>
        _proxy.ProxyAsync(context.HttpContext, _friend, _remoteItemId, context.HttpContext.RequestAborted);
}
