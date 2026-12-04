using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Api;

/// <summary>
/// The sharing side: friends' servers that watch this library register here, and their apps
/// stream from here over direct links.
/// </summary>
[ApiController]
[Route("Jellyshare")]
public class ShareController : ControllerBase
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly DirectLinkTracker _tracker;
    private readonly ILogger<ShareController> _logger;

    public ShareController(ILibraryManager libraryManager, IUserManager userManager, DirectLinkTracker tracker, ILogger<ShareController> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _tracker = tracker;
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
        var config = plugin.Configuration;
        if (!config.AllowDirectLinks)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "This server does not allow direct links.");
        }

        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId) || _userManager.GetUserById(userId) is not { } user)
        {
            return Unauthorized();
        }

        var serverId = (body.ServerId ?? string.Empty).Trim();

        // A new registration (and secret) every time, so re-registering kills the old links.
        var peer = new SharePeer
        {
            UserId = userId,
            ServerId = serverId,
            Secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            UserName = user.Username,
            ServerName = (body.ServerName ?? string.Empty).Trim(),
            Created = DateTime.UtcNow,
        };

        plugin.Mutate(c => c.Peers = c.Peers
            .Where(p => !(p.UserId == userId && p.ServerId == serverId))
            .Append(peer)
            .ToList());

        _logger.LogInformation("Jellyshare: {Server} registered for direct links as {User}", peer.ServerName, user.Username);
        return Ok(new { PeerId = peer.Id.ToString("N"), peer.Secret });
    }

    /// <summary>Lets a friend's server check its registration is still valid (not revoked).</summary>
    [HttpGet("Peer/{id}")]
    [Authorize]
    public ActionResult PeerStatus([FromRoute] Guid id)
    {
        var config = Plugin.Instance!.Configuration;
        var ok = config.AllowDirectLinks
            && Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId)
            && config.Peers.Any(p => p.Id == id && p.UserId == userId);
        return ok ? NoContent() : NotFound();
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

        Plugin.Instance!.Mutate(c => c.Peers = c.Peers.Where(p => !(p.Id == id && p.UserId == userId)).ToList());
        return NoContent();
    }

    /// <summary>Removes a friend's registration. Every direct link it made stops working at once.</summary>
    [HttpDelete("Peers/{id}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult Revoke([FromRoute] Guid id)
    {
        Plugin.Instance!.Mutate(c => c.Peers = c.Peers.Where(p => p.Id != id).ToList());
        return NoContent();
    }

    /// <summary>
    /// Serves a shared file to a friend's app. Anonymous because apps can't log in to this server;
    /// the link's signature, age, idle time and the friend user's access decide.
    /// </summary>
    [HttpGet("Direct/{peerId}/{itemId}")]
    [HttpHead("Direct/{peerId}/{itemId}")]
    [AllowAnonymous]
    public ActionResult Direct([FromRoute] Guid peerId, [FromRoute] Guid itemId, [FromQuery] long t, [FromQuery] string? sig)
    {
        var config = Plugin.Instance!.Configuration;
        var now = DateTimeOffset.UtcNow;
        var peer = config.Peers.FirstOrDefault(p => p.Id == peerId);

        if (!config.AllowDirectLinks
            || peer is null
            || !DirectLinks.SignatureMatches(peer.Secret, peerId.ToString("N"), itemId.ToString("N"), t, sig))
        {
            return NotFound();
        }

        if (!DirectLinks.WithinMaxAge(t, now, config.LinkMaxHours)
            || !_tracker.TryTouch(sig!, t, now, config.LinkIdleMinutes, config.LinkMaxHours))
        {
            // Expired: the friend's app should ask its own server again, which makes a new link.
            return StatusCode(StatusCodes.Status410Gone);
        }

        // Access is re-checked on every request, so disabling the user or unsharing a library works at once.
        var user = _userManager.GetUserById(peer.UserId);
        if (user is null
            || user.HasPermission(PermissionKind.IsDisabled)
            || _libraryManager.GetItemById(itemId) is not Video item
            || !item.IsVisibleStandalone(user)
            || item.IsShortcut
            || string.IsNullOrEmpty(item.Path)
            || !System.IO.File.Exists(item.Path))
        {
            return NotFound();
        }

        if (peer.LastUsed is null || now.UtcDateTime - peer.LastUsed.Value > TimeSpan.FromMinutes(10))
        {
            peer.LastUsed = now.UtcDateTime; // saved with the next config change; display only
        }

        return PhysicalFile(item.Path, MimeTypes.GetMimeType(item.Path) ?? "application/octet-stream", enableRangeProcessing: true);
    }
}

public class RegisterRequest
{
    public string? ServerId { get; set; }

    public string? ServerName { get; set; }
}
