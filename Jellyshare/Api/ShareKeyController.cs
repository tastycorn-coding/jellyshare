using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Api;

/// <summary>
/// Read-only keys, one per friend. Everything under Shared answers only to such a key, sent in the
/// <see cref="ShareKey.HeaderName"/> header, and only reads: a list of what's shared, and the files.
/// These are anonymous to Jellyfin because the key isn't a Jellyfin login, on purpose.
/// </summary>
[ApiController]
[Route("Jellyshare")]
public class ShareKeyController : ControllerBase
{
    private readonly ShareAccess _access;
    private readonly IServerApplicationHost _appHost;
    private readonly ILogger<ShareKeyController> _logger;

    public ShareKeyController(ShareAccess access, IServerApplicationHost appHost, ILogger<ShareKeyController> logger)
    {
        _access = access;
        _appHost = appHost;
        _logger = logger;
    }

    /// <summary>Makes a key for one friend. This answer is the only time it is shown.</summary>
    [HttpPost("Keys")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> CreateKey([FromBody] CreateKeyRequest body)
    {
        var name = ShareController.Limit(body.Name, 100);
        if (name.Length == 0)
        {
            return BadRequest("Enter who the key is for.");
        }

        var libraries = _access.ExistingLibraries(body.LibraryIds);
        if (libraries.Count == 0)
        {
            return BadRequest("Tick at least one library to share.");
        }

        var peer = new SharePeer { ServerName = name, Secret = ShareKey.NewSecret(), LibraryIds = libraries };
        Plugin.Instance!.Mutate(c => c.Peers = c.Peers.Append(peer).ToList());
        _logger.LogInformation("Jellyshare: made a read-only key for {Name}", name);

        Response.Headers.CacheControl = "no-store";
        return Ok(new { peer.Id, Key = ShareKey.Format(peer.Id, peer.Secret) });
    }

    /// <summary>Lets a friend's server check its key, and what else it may do.</summary>
    [HttpGet("Shared")]
    [AllowAnonymous]
    public ActionResult<object> Status() =>
        Caller() is { } peer
            ? Ok(new { ServerName = _appHost.FriendlyName, Direct = Plugin.Instance!.Configuration.AllowDirectLinks, peer.AllowReshare })
            : Unauthorized();

    /// <summary>Your own movies, shows or episodes in the libraries the key opens.</summary>
    [HttpGet("Shared/Items")]
    [AllowAnonymous]
    public ActionResult<object> Items([FromQuery] string? type)
    {
        if (Caller() is not { } peer)
        {
            return Unauthorized();
        }

        return ShareAccess.TryParseKind(type, out var kind) ? Ok(new { Items = _access.OwnItems(peer, kind) }) : BadRequest();
    }

    /// <summary>Friends of friends: what your friends let you pass on, if you share that with this friend.</summary>
    [HttpGet("Shared/FriendsItems")]
    [AllowAnonymous]
    public ActionResult<object> FriendsItems([FromQuery] string? type)
    {
        if (Caller() is not { } peer)
        {
            return Unauthorized();
        }

        if (!peer.ShareFriendsLibraries)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        return ShareAccess.TryParseKind(type, out var kind) ? Ok(new { Items = _access.PassedOnItems(kind) }) : BadRequest();
    }

    /// <summary>
    /// A file, for the friend's server itself: when it relays or converts. Apps use signed direct
    /// links instead (<see cref="ShareController.Direct"/>), so they never see the key.
    /// </summary>
    [HttpGet("Shared/Stream/{itemId}")]
    [HttpHead("Shared/Stream/{itemId}")]
    [AllowAnonymous]
    public ActionResult Stream([FromRoute] Guid itemId) =>
        Caller() is { } peer ? _access.Open(peer, itemId, HttpContext) : Unauthorized();

    private SharePeer? Caller()
    {
        Response.Headers.CacheControl = "private, no-store";
        return ShareKey.Find(Request.Headers[ShareKey.HeaderName], Plugin.Instance!.Configuration.Peers);
    }
}

public class CreateKeyRequest
{
    /// <summary>Gets or sets who the key is for.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the libraries it opens.</summary>
    public List<Guid>? LibraryIds { get; set; }
}
