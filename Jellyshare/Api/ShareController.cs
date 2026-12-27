using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Api;

/// <summary>
/// The sharing side: friends' servers that watch this library with a user you made register here
/// (those with a key use <see cref="ShareKeyController"/>), and the apps of both stream from here
/// over direct links.
/// </summary>
[ApiController]
[Route("Jellyshare")]
public class ShareController : ControllerBase
{
    private readonly IUserManager _userManager;
    private readonly DirectLinkTracker _tracker;
    private readonly ShareAccess _access;
    private readonly ILogger<ShareController> _logger;

    public ShareController(IUserManager userManager, DirectLinkTracker tracker, ShareAccess access, ILogger<ShareController> logger)
    {
        _userManager = userManager;
        _tracker = tracker;
        _access = access;
        _logger = logger;
    }

    /// <summary>
    /// Called by a friend's Jellyshare, logged in as the user made for them. Returns a secret for
    /// creating direct links. Links only ever open what that user can see.
    /// </summary>
    [HttpPost("Peer/Register")]
    [Authorize]
    public ActionResult<object> Register([FromBody] RegisterRequest body)
    {
        var plugin = Plugin.Instance!;
        if (!plugin.Configuration.AllowDirectLinks)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "This server does not allow direct links.");
        }

        if (!ReshareRules.TryGetUserId(User, out var userId) || userId == Guid.Empty || _userManager.GetUserById(userId) is not { } user)
        {
            return Unauthorized();
        }

        var serverId = Limit(body.ServerId, 64);
        var previous = plugin.Configuration.Peers.FirstOrDefault(p => p.UserId == userId && p.ServerId == serverId);

        // A new registration (and secret) every time, so re-registering kills the old links.
        // The owner's choices about passing the library on carry over.
        var peer = new SharePeer
        {
            UserId = userId,
            ServerId = serverId,
            Secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            UserName = user.Username,
            ServerName = Limit(body.ServerName, 100),
            AllowReshare = previous?.AllowReshare ?? false,
            ShareFriendsLibraries = previous?.ShareFriendsLibraries ?? false,
            Created = DateTime.UtcNow,
        };

        // Any logged-in user can call this, so each user keeps only a few registrations.
        plugin.Mutate(c =>
        {
            var others = c.Peers.Where(p => !(p.UserId == userId && p.ServerId == serverId)).ToList();
            var stale = others.Where(p => p.UserId == userId).OrderByDescending(p => p.Created).Skip(MaxPeersPerUser - 1).Select(p => p.Id).ToHashSet();
            c.Peers = others.Where(p => !stale.Contains(p.Id)).Append(peer).ToList();
        });

        _logger.LogInformation("Jellyshare: {Server} registered for direct links as {User}", peer.ServerName, user.Username);
        return Ok(new { PeerId = peer.Id.ToString("N"), peer.Secret, peer.AllowReshare });
    }

    /// <summary>
    /// Lets a friend's server check its registration is still valid (not revoked), and whether it
    /// may pass this library on to its own friends.
    /// </summary>
    [HttpGet("Peer/{id}")]
    [Authorize]
    public ActionResult PeerStatus([FromRoute] Guid id)
    {
        var config = Plugin.Instance!.Configuration;
        var peer = Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId)
            ? config.Peers.FirstOrDefault(p => p.Id == id && !p.IsKey && p.UserId == userId)
            : null;
        return config.AllowDirectLinks && peer is not null ? Ok(new { peer.AllowReshare }) : NotFound();
    }

    /// <summary>A friend's server dropping its own registration, when they remove you.</summary>
    [HttpDelete("Peer/{id}")]
    [Authorize]
    public ActionResult Unregister([FromRoute] Guid id)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId))
        {
            return Unauthorized();
        }

        Plugin.Instance!.Mutate(c => c.Peers = c.Peers.Where(p => p.IsKey || !(p.Id == id && p.UserId == userId)).ToList());
        return NoContent();
    }

    /// <summary>Removes a friend's key or registration. It and every direct link it made stop working at once.</summary>
    [HttpDelete("Peers/{id}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult Revoke([FromRoute] Guid id)
    {
        Plugin.Instance!.Mutate(c => c.Peers = c.Peers.Where(p => p.Id != id).ToList());
        return NoContent();
    }

    /// <summary>The friends-of-friends switches for a friend's server watching this library, and which libraries a key opens.</summary>
    [HttpPost("Peers/{id}/Options")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult SetPeerOptions([FromRoute] Guid id, [FromBody] PeerOptionsRequest body)
    {
        var plugin = Plugin.Instance!;
        var peer = plugin.Configuration.Peers.FirstOrDefault(p => p.Id == id);
        if (peer is null)
        {
            return NotFound();
        }

        var libraries = _access.ExistingLibraries(body.LibraryIds);
        if (body.LibraryIds is not null && (!peer.IsKey || libraries.Count == 0))
        {
            return BadRequest("A key has to open at least one library. Revoke it to stop sharing.");
        }

        plugin.Mutate(_ =>
        {
            if (body.LibraryIds is not null)
            {
                peer.LibraryIds = libraries;
            }

            if (body.AllowReshare is bool allow)
            {
                peer.AllowReshare = allow;
            }

            if (body.ShareFriendsLibraries is bool share)
            {
                peer.ShareFriendsLibraries = share;
            }
        });

        return NoContent();
    }

    /// <summary>
    /// Friends of friends: what this server may pass on to the calling friend's server.
    /// Only items from friends who allow it, who can serve direct links, and that came to this
    /// server directly (one step). 403 if this server doesn't share friends' libraries with the caller.
    /// </summary>
    [HttpGet("Reshare/Items")]
    [Authorize]
    public ActionResult<object> ResharedItems([FromQuery] string type)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId)
            || ReshareRules.PeerSharingFriendsLibraries(userId) is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        return ShareAccess.TryParseKind(type, out var kind)
            ? Ok(new { Items = _access.PassedOnItems(kind) })
            : BadRequest("type must be Movie, Series or Episode");
    }

    /// <summary>
    /// Serves a shared file to a friend's app. Anonymous because apps can't log in to this server;
    /// the link's signature, age, idle time and what the friend may see (<see cref="ShareAccess"/>) decide.
    /// For an item this server got from its own friend, the app is redirected to that friend
    /// instead: video for friends of friends never passes through here.
    /// </summary>
    [HttpGet("Direct/{peerId}/{itemId}")]
    [HttpHead("Direct/{peerId}/{itemId}")]
    [AllowAnonymous]
    public ActionResult Direct([FromRoute] Guid peerId, [FromRoute] Guid itemId, [FromQuery] long t, [FromQuery] string? sig, [FromQuery] int r = 0)
    {
        var config = Plugin.Instance!.Configuration;
        var now = DateTimeOffset.UtcNow;
        var peer = config.Peers.FirstOrDefault(p => p.Id == peerId);
        var reshare = r == 1;

        if (!config.AllowDirectLinks
            || peer is null
            || !DirectLinks.SignatureMatches(peer.Secret, peerId.ToString("N"), itemId.ToString("N"), t, sig, reshare))
        {
            return NotFound();
        }

        // A link passed on to a friend of a friend: only if the owner allows it.
        if (reshare && !peer.AllowReshare)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!DirectLinks.WithinMaxAge(t, now, config.LinkMaxHours)
            || !_tracker.TryTouch(sig!, t, now, config.LinkIdleMinutes, config.LinkMaxHours))
        {
            // Expired: the friend's app should ask its own server again, which makes a new link.
            return StatusCode(StatusCodes.Status410Gone);
        }

        return _access.Open(peer, itemId, HttpContext);
    }

    /// <summary>Registrations kept per user; the oldest go first.</summary>
    private const int MaxPeersPerUser = 5;

    internal static string Limit(string? text, int length)
    {
        var cleaned = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > length ? cleaned[..length] : cleaned;
    }
}

public class RegisterRequest
{
    public string? ServerId { get; set; }

    public string? ServerName { get; set; }
}

public class PeerOptionsRequest
{
    public bool? AllowReshare { get; set; }

    public bool? ShareFriendsLibraries { get; set; }

    /// <summary>Gets or sets the libraries a key opens; null leaves them as they are.</summary>
    public List<Guid>? LibraryIds { get; set; }
}
