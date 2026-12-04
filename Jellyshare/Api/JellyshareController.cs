using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net.Http;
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

    /// <summary>Adds a friend by logging in to their server. The password is used once and not stored.</summary>
    [HttpPost("Friends")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> AddFriend([FromBody] AddFriendRequest body, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(body.Url?.Trim(), UriKind.Absolute, out var uri) || !Sharing.NetworkRules.IsSafeAddress(uri))
        {
            return BadRequest("Enter the friend's server address, starting with https:// (plain http only works for an address on your own network, so the password isn't sent unencrypted).");
        }

        var friend = new FriendServer
        {
            Name = string.IsNullOrWhiteSpace(body.Name) ? uri.Host : body.Name.Trim(),
            Url = uri.ToString().TrimEnd('/'),
            Username = body.Username?.Trim() ?? string.Empty,
            CfAccessClientId = body.CfAccessClientId?.Trim() ?? string.Empty,
            CfAccessClientSecret = body.CfAccessClientSecret?.Trim() ?? string.Empty,
        };

        return await ConnectAsync(friend, body.Password ?? string.Empty, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds a friend from the invite code they sent: their server creates your user, and Jellyshare
    /// logs in with it. No username or password to type.
    /// </summary>
    [HttpPost("Friends/FromInvite")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> AddFriendFromInvite([FromBody] InviteFriendRequest body, CancellationToken cancellationToken)
    {
        if (!Sharing.InviteCodes.TryParse(body.Code, out var url, out var token))
        {
            return BadRequest("That doesn't look like a Jellyshare invite code. Paste the whole code, starting with " + Sharing.InviteCodes.Prefix);
        }

        var friend = new FriendServer
        {
            Url = url,
            CfAccessClientId = body.CfAccessClientId?.Trim() ?? string.Empty,
            CfAccessClientSecret = body.CfAccessClientSecret?.Trim() ?? string.Empty,
        };

        string password;
        try
        {
            var (userName, pw, serverName) = await _friendClient.RedeemInviteAsync(friend, token, _appHost.FriendlyName, cancellationToken).ConfigureAwait(false);
            friend.Username = userName;
            friend.Name = !string.IsNullOrWhiteSpace(body.Name) ? body.Name.Trim()
                : !string.IsNullOrWhiteSpace(serverName) ? serverName
                : new Uri(url).Host;
            password = pw;
        }
        catch (FriendServerException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return BadRequest("Could not reach their server: " + ex.Message);
        }

        return await ConnectAsync(friend, password, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Logs in, sets up direct links if they can, saves the friend and starts a sync.</summary>
    private async Task<ActionResult<object>> ConnectAsync(FriendServer friend, string password, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance!;
        try
        {
            await _friendClient.LoginAsync(friend, password, cancellationToken).ConfigureAwait(false);
        }
        catch (FriendServerException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return BadRequest("Could not reach that address: " + ex.Message);
        }

        // If the friend runs Jellyshare too, set up direct links. Failure just means relaying.
        try
        {
            await _friendClient.RegisterPeerAsync(friend, _appHost.SystemId, _appHost.FriendlyName, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogInformation(ex, "Jellyshare: {Friend} did not accept direct-link registration", friend.Name);
        }

        plugin.Mutate(c => c.Friends = c.Friends.Append(friend).ToList());

        // Import their library right away instead of waiting for 3am.
        _taskManager.QueueScheduledTask<SyncTask>();
        return Ok(new { friend.Id, friend.Name, Direct = Sharing.DirectRouter.CanLinkDirectly(friend) });
    }

    /// <summary>
    /// Logs in again with a new password, keeping the friend's id, so their movies and episodes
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

        // Log in on a copy, so a failed attempt leaves the saved login alone.
        var attempt = new FriendServer
        {
            Id = friend.Id,
            Url = friend.Url,
            Username = string.IsNullOrWhiteSpace(body.Username) ? friend.Username : body.Username.Trim(),
            CfAccessClientId = friend.CfAccessClientId,
            CfAccessClientSecret = friend.CfAccessClientSecret,
        };

        try
        {
            await _friendClient.LoginAsync(attempt, body.Password ?? string.Empty, cancellationToken).ConfigureAwait(false);
        }
        catch (FriendServerException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return BadRequest("Could not reach their server: " + ex.Message);
        }

        try
        {
            await _friendClient.RegisterPeerAsync(attempt, _appHost.SystemId, _appHost.FriendlyName, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogInformation(ex, "Jellyshare: {Friend} did not accept direct-link registration", friend.Name);
        }

        plugin.Mutate(_ =>
        {
            friend.Username = attempt.Username;
            friend.AccessToken = attempt.AccessToken;
            friend.RemoteUserId = attempt.RemoteUserId;
            friend.PeerId = attempt.PeerId;
            friend.PeerSecret = attempt.PeerSecret;
            friend.LastSyncResult = "Reconnected.";
        });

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
}

public class InviteFriendRequest
{
    [Required]
    public string? Code { get; set; }

    /// <summary>Gets or sets what to call them; defaults to their server's name.</summary>
    public string? Name { get; set; }

    public string? CfAccessClientId { get; set; }

    public string? CfAccessClientSecret { get; set; }
}

public class AddFriendRequest
{
    public string? Name { get; set; }

    [Required]
    public string? Url { get; set; }

    [Required]
    public string? Username { get; set; }

    public string? Password { get; set; }

    public string? CfAccessClientId { get; set; }

    public string? CfAccessClientSecret { get; set; }
}
