using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sync;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Api;

[ApiController]
[Route("Jellyshare")]
public class JellyshareController : ControllerBase
{
    private readonly FriendClient _friendClient;
    private readonly FriendSyncService _sync;
    private readonly ITaskManager _taskManager;
    private readonly IServerApplicationHost _appHost;
    private readonly NewMediaVisibility _visibility;
    private readonly FriendStreamProxy _proxy;
    private readonly ILogger<JellyshareController> _logger;

    public JellyshareController(
        FriendClient friendClient,
        FriendSyncService sync,
        ITaskManager taskManager,
        IServerApplicationHost appHost,
        NewMediaVisibility visibility,
        FriendStreamProxy proxy,
        ILogger<JellyshareController> logger)
    {
        _friendClient = friendClient;
        _sync = sync;
        _taskManager = taskManager;
        _appHost = appHost;
        _visibility = visibility;
        _proxy = proxy;
        _logger = logger;
    }

    /// <summary>
    /// Adds a friend with the read-only key they made for you, or by logging in to their server
    /// with a user they made. A password is used once and not stored.
    /// </summary>
    [HttpPost("Friends")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> AddFriend([FromBody] AddFriendRequest body, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(body.Url?.Trim(), UriKind.Absolute, out var uri) || !Sharing.NetworkRules.IsSafeAddress(uri))
        {
            return BadRequest("Enter the friend's server address, starting with https:// (plain http only works for an address on your own network, so the password isn't sent unencrypted).");
        }

        if (KeyProblem(body.Key) is { } keyProblem)
        {
            return BadRequest(keyProblem);
        }

        if (string.IsNullOrWhiteSpace(body.Key) && string.IsNullOrWhiteSpace(body.Username))
        {
            return BadRequest("Enter the key your friend made for you, or a username and password.");
        }

        var friend = new FriendServer
        {
            Name = string.IsNullOrWhiteSpace(body.Name) ? uri.Host : body.Name.Trim(),
            Url = uri.ToString().TrimEnd('/'),
            ShareKey = body.Key?.Trim() ?? string.Empty,
            Username = string.IsNullOrWhiteSpace(body.Key) ? body.Username!.Trim() : string.Empty,
            CfAccessClientId = body.CfAccessClientId?.Trim() ?? string.Empty,
            CfAccessClientSecret = body.CfAccessClientSecret?.Trim() ?? string.Empty,
        };

        if (await LogInAsync(friend, body.Password ?? string.Empty, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return BadRequest(problem);
        }

        Plugin.Instance!.Mutate(c => c.Friends = c.Friends.Append(friend).ToList());

        // Import their library right away instead of waiting for 3am.
        _taskManager.QueueScheduledTask<SyncTask>();
        return Ok(new { friend.Id, friend.Name, Direct = Sharing.DirectRouter.CanLinkDirectly(friend) });
    }

    /// <summary>
    /// Checks the key, or logs in and, if they run Jellyshare too, sets up direct links (failing
    /// that just means relaying). Returns what to tell the admin if the login didn't work, else null.
    /// </summary>
    private async Task<string?> LogInAsync(FriendServer friend, string password, CancellationToken cancellationToken)
    {
        try
        {
            if (friend.UsesKey)
            {
                await _friendClient.CheckKeyAsync(friend, cancellationToken).ConfigureAwait(false);
                return null;
            }

            await _friendClient.LoginAsync(friend, password, cancellationToken).ConfigureAwait(false);
        }
        catch (FriendServerException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (IsNetworkTrouble(ex, cancellationToken))
        {
            return "Could not reach that address: " + ex.Message;
        }

        try
        {
            await _friendClient.RegisterPeerAsync(friend, _appHost.SystemId, _appHost.FriendlyName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNetworkTrouble(ex, cancellationToken))
        {
            _logger.LogInformation(ex, "Jellyshare: {Friend} did not accept direct-link registration", friend.Name);
        }

        return null;
    }

    /// <summary>What's wrong with a pasted key, or null if it's fine or there is none.</summary>
    private static string? KeyProblem(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || Sharing.ShareKey.TryParse(key, out _, out _))
        {
            return null;
        }

        return Sharing.ShareKey.LooksLikeJellyfinApiKey(key)
            ? "That is one of Jellyfin's own API keys, which gives full control of your friend's server. Ask them to delete it, and to make you a key on their Jellyshare page instead."
            : "That doesn't look like a Jellyshare key. Paste all of it, starting with " + Sharing.ShareKey.Prefix + ".";
    }

    private static bool IsNetworkTrouble(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    /// <summary>
    /// Logs in again with a new password or key, keeping the friend's id, so their movies and episodes
    /// (and your watched status on them) stay as they are. For when the friend signed out the
    /// Jellyshare device, changed your password, or the login otherwise stopped working.
    /// </summary>
    [HttpPost("Friends/{id}/Reconnect")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> Reconnect([FromRoute] Guid id, [FromBody] ReconnectRequest body, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance!;
        var friend = plugin.Configuration.Friends.FirstOrDefault(f => f.Id == id);
        if (friend is null)
        {
            return NotFound();
        }

        if (!Uri.TryCreate(friend.Url, UriKind.Absolute, out var saved) || !Sharing.NetworkRules.IsSafeAddress(saved))
        {
            return BadRequest("Their address is plain http over the internet, which would send the password unencrypted. Remove this friend and add them again with their https address.");
        }

        if (KeyProblem(body.Key) is { } keyProblem)
        {
            return BadRequest(keyProblem);
        }

        if (friend.UsesKey && string.IsNullOrWhiteSpace(body.Key) && string.IsNullOrWhiteSpace(body.Username))
        {
            return BadRequest("Paste the new key your friend made for you.");
        }

        // Log in on a copy, so a failed attempt leaves the saved login alone.
        var attempt = new FriendServer
        {
            Id = friend.Id,
            Name = friend.Name,
            Url = friend.Url,
            ShareKey = body.Key?.Trim() ?? string.Empty,
            Username = !string.IsNullOrWhiteSpace(body.Key) ? string.Empty
                : string.IsNullOrWhiteSpace(body.Username) ? friend.Username : body.Username.Trim(),
            CfAccessClientId = friend.CfAccessClientId,
            CfAccessClientSecret = friend.CfAccessClientSecret,
        };

        if (await LogInAsync(attempt, body.Password ?? string.Empty, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return BadRequest(problem);
        }

        // Going from a login to a key: the login isn't needed any more, so end it on their server.
        var old = new FriendServer
        {
            Id = friend.Id,
            Url = friend.Url,
            AccessToken = attempt.UsesKey ? friend.AccessToken : string.Empty,
            PeerId = friend.PeerId,
            CfAccessClientId = friend.CfAccessClientId,
            CfAccessClientSecret = friend.CfAccessClientSecret,
        };

        plugin.Mutate(_ =>
        {
            friend.ShareKey = attempt.ShareKey;
            friend.AllowsReshare = attempt.AllowsReshare;
            friend.Username = attempt.Username;
            friend.AccessToken = attempt.AccessToken;
            friend.RemoteUserId = attempt.RemoteUserId;
            friend.PeerId = attempt.PeerId;
            friend.PeerSecret = attempt.PeerSecret;
            friend.LastSyncResult = "Reconnected.";
        });
        await _friendClient.SignOffAsync(old, cancellationToken).ConfigureAwait(false);

        _taskManager.QueueScheduledTask<SyncTask>();
        return Ok(new { Direct = Sharing.DirectRouter.CanLinkDirectly(friend) });
    }

    /// <summary>
    /// Removes a friend: signs out of their server and drops our direct-link registration there
    /// (best effort), then syncs so their movies and episodes leave your library now.
    /// </summary>
    [HttpDelete("Friends/{id}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> RemoveFriend([FromRoute] Guid id, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance!;
        var friend = plugin.Configuration.Friends.FirstOrDefault(f => f.Id == id);
        if (friend is null)
        {
            return NoContent();
        }

        plugin.Mutate(c => c.Friends = c.Friends.Where(f => f.Id != id).ToList());
        await _friendClient.SignOffAsync(friend, cancellationToken).ConfigureAwait(false);

        _taskManager.QueueScheduledTask<SyncTask>();
        return NoContent();
    }

    /// <summary>Keeps a friend's items out of (or lets them back into) "Recently Added".</summary>
    [HttpPost("Friends/{id}/HideFromNew")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> SetHideFromNew([FromRoute] Guid id, [FromQuery] bool hide, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance!;
        var friend = plugin.Configuration.Friends.FirstOrDefault(f => f.Id == id);
        if (friend is null)
        {
            return NotFound();
        }

        plugin.Mutate(_ => friend.HideFromNew = hide);
        var changed = await _visibility.ApplyAllAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new { Changed = changed });
    }

    /// <summary>Whether to also import what this friend passes on from their friends.</summary>
    [HttpPost("Friends/{id}/IncludeFriendsOfFriends")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult SetIncludeFriendsOfFriends([FromRoute] Guid id, [FromQuery] bool include)
    {
        var plugin = Plugin.Instance!;
        var friend = plugin.Configuration.Friends.FirstOrDefault(f => f.Id == id);
        if (friend is null)
        {
            return NotFound();
        }

        plugin.Mutate(_ => friend.IncludeFriendsOfFriends = include);
        _taskManager.QueueScheduledTask<SyncTask>();
        return NoContent();
    }

    /// <summary>Moves a friend up in priority (earlier friends win duplicates).</summary>
    [HttpPost("Friends/{id}/MoveUp")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult MoveUp([FromRoute] Guid id)
    {
        Plugin.Instance!.Mutate(c =>
        {
            var friends = c.Friends.ToList();
            var i = friends.FindIndex(f => f.Id == id);
            if (i > 0)
            {
                (friends[i - 1], friends[i]) = (friends[i], friends[i - 1]);
                c.Friends = friends;
            }
        });

        return NoContent();
    }

    /// <summary>Runs a sync and waits for the result ("Sync now" button).</summary>
    [HttpPost("Sync")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> SyncNow(CancellationToken cancellationToken)
    {
        var summary = await _sync.SyncAsync(null, cancellationToken).ConfigureAwait(false);
        return Ok(new { summary.Changed, summary.Messages });
    }

    /// <summary>Starts a sync in the background (after settings are saved).</summary>
    [HttpPost("Sync/Queue")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult QueueSync()
    {
        _taskManager.QueueScheduledTask<SyncTask>();
        return NoContent();
    }

    /// <summary>
    /// Fetches a friend's movie for this server. The .strm files point here at the loopback address.
    /// Anonymous because Jellyfin reads .strm addresses without a login. Only requests made on this
    /// machine are served, and the signature limits a link to the item Jellyshare wrote it for.
    /// Apps don't call this: their stream requests are redirected or relayed by DirectStreamRedirectFilter.
    /// Jellyfin itself still uses it for reading file details and for converting video.
    /// </summary>
    [HttpGet("Stream/{friendId}/{itemId}")]
    [HttpHead("Stream/{friendId}/{itemId}")]
    [AllowAnonymous]
    public async Task Stream([FromRoute] Guid friendId, [FromRoute] string itemId, [FromQuery] string? sig, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        var friend = config.Friends.FirstOrDefault(f => f.Id == friendId && f.Enabled);
        if (!Sharing.NetworkRules.IsFromThisMachine(HttpContext) || friend is null || !StreamSigner.Verify(config.SigningSecret, friendId, itemId, sig))
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await _proxy.ProxyAsync(HttpContext, friend, itemId, cancellationToken).ConfigureAwait(false);
    }
}

public class ReconnectRequest
{
    /// <summary>Gets or sets a different username, if the friend made you a new user. Optional.</summary>
    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>Gets or sets a key the friend made for you, instead of a username and password.</summary>
    public string? Key { get; set; }
}

public class AddFriendRequest
{
    public string? Name { get; set; }

    [Required]
    public string? Url { get; set; }

    /// <summary>Gets or sets the read-only key the friend made for you.</summary>
    public string? Key { get; set; }

    /// <summary>Gets or sets a username on their server, when there is no key.</summary>
    public string? Username { get; set; }

    public string? Password { get; set; }

    public string? CfAccessClientId { get; set; }

    public string? CfAccessClientSecret { get; set; }
}
