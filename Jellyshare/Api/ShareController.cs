using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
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
        if (!plugin.Configuration.AllowDirectLinks)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "This server does not allow direct links.");
        }

        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId) || _userManager.GetUserById(userId) is not { } user)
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
            ? config.Peers.FirstOrDefault(p => p.Id == id && p.UserId == userId)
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

    /// <summary>The two friends-of-friends switches for a friend's server watching this library.</summary>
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

        plugin.Mutate(_ =>
        {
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

        var config = Plugin.Instance!.Configuration;
        var roots = new[] { config.LibraryPath, config.ShowsLibraryPath }
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Trim())))
            .ToList();

        IEnumerable<BaseItem> Under(BaseItemKind kind) => _libraryManager
            .GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { kind }, Recursive = true, IsVirtualItem = false })
            .Where(i => i.Path is not null && roots.Any(r => Sync.FriendSyncService.IsInside(i.Path, r)));

        List<RemoteItem> items;
        switch (type)
        {
            case "Movie":
                items = Under(BaseItemKind.Movie).Where(i => ReshareRules.TryGetReshareOrigin(i, out _)).Select(ToRemote).ToList();
                break;
            case "Episode":
                items = Under(BaseItemKind.Episode).Where(i => ReshareRules.TryGetReshareOrigin(i, out _)).Select(ToRemote).ToList();
                break;
            case "Series":
                items = Under(BaseItemKind.Series).Select(ToRemote).ToList();
                break;
            default:
                return BadRequest("type must be Movie, Series or Episode");
        }

        return Ok(new { Items = items });
    }

    /// <summary>
    /// Friends of friends: one of the owner's separate subtitle files, from the copy this server
    /// keeps next to its .strm. Same access as <see cref="ResharedItems"/>; subtitles are small,
    /// so unlike video they are served from here.
    /// </summary>
    [HttpGet("Reshare/Subtitles/{itemId}/{index}")]
    [Authorize]
    public ActionResult ResharedSubtitle([FromRoute] Guid itemId, [FromRoute] int index)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId)
            || ReshareRules.PeerSharingFriendsLibraries(userId) is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (_libraryManager.GetItemById(itemId) is not Video item || !ReshareRules.TryGetReshareOrigin(item, out _))
        {
            return NotFound();
        }

        var stream = ExternalSubtitles(item).FirstOrDefault(s => s.Index == index);
        var folder = Path.GetDirectoryName(item.Path);
        if (stream?.Path is null || folder is null
            || !string.Equals(Path.GetDirectoryName(Path.GetFullPath(stream.Path)), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase)
            || !System.IO.File.Exists(stream.Path))
        {
            return NotFound();
        }

        return PhysicalFile(stream.Path, "text/plain; charset=utf-8");
    }

    /// <summary>
    /// Serves a shared file to a friend's app. Anonymous because apps can't log in to this server;
    /// the link's signature, age, idle time and the friend user's access decide.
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

        // Access is re-checked on every request, so disabling the user or unsharing a library works at once.
        var user = _userManager.GetUserById(peer.UserId);
        if (user is null
            || user.HasPermission(PermissionKind.IsDisabled)
            || _libraryManager.GetItemById(itemId) is not Video item)
        {
            return NotFound();
        }

        if (peer.LastUsed is null || now.UtcDateTime - peer.LastUsed.Value > TimeSpan.FromMinutes(10))
        {
            peer.LastUsed = now.UtcDateTime; // saved with the next config change; display only
        }

        if (item.IsShortcut)
        {
            // Friend of a friend: send the app straight to the owner.
            if (!peer.ShareFriendsLibraries || !ReshareRules.TryGetReshareOrigin(item, out var origin)
                || !DirectRouter.TryParseStreamPath(item.ShortcutPath, out _, out var originItemId))
            {
                return NotFound();
            }

            return Redirect(DirectLinks.Create(origin, originItemId, now, reshare: true));
        }

        if (!item.IsVisibleStandalone(user) || string.IsNullOrEmpty(item.Path) || !System.IO.File.Exists(item.Path))
        {
            return NotFound();
        }

        return PhysicalFile(item.Path, MimeTypes.GetMimeType(item.Path) ?? "application/octet-stream", enableRangeProcessing: true);
    }

    /// <summary>Registrations kept per user; the oldest go first.</summary>
    private const int MaxPeersPerUser = 5;

    private static string Limit(string? text, int length)
    {
        var cleaned = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > length ? cleaned[..length] : cleaned;
    }

    private static RemoteItem ToRemote(BaseItem item) => new()
    {
        Id = item.Id.ToString("N"),
        Name = item.Name,
        ProductionYear = item.ProductionYear,
        LocationType = "FileSystem",
        ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase),
        SeriesId = (item as Episode)?.SeriesId.ToString("N"),
        ParentIndexNumber = item.ParentIndexNumber,
        IndexNumber = item.IndexNumber,
        IndexNumberEnd = (item as Episode)?.IndexNumberEnd,
        MediaStreams = item is Video video
            ? ExternalSubtitles(video).Select(s => new RemoteStream
            {
                Type = "Subtitle",
                Index = s.Index,
                Codec = s.Codec,
                Language = s.Language,
                Title = s.Title,
                IsExternal = true,
                IsDefault = s.IsDefault,
                IsForced = s.IsForced,
                IsHearingImpaired = s.IsHearingImpaired,
            }).ToList()
            : null,
    };

    /// <summary>A Jellyshare item's separate text subtitle files, as Jellyfin found them next to its .strm.</summary>
    private static IEnumerable<MediaBrowser.Model.Entities.MediaStream> ExternalSubtitles(Video video) =>
        video.GetMediaStreams().Where(s => s.IsExternal
            && s.Type == MediaBrowser.Model.Entities.MediaStreamType.Subtitle
            && RemoteStream.SidecarExtension(s.Codec) is not null);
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
}
