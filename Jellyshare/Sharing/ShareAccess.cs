using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sync;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Jellyshare.Sharing;

/// <summary>
/// What a friend's server may list and play here. Two kinds: a key opens the libraries chosen for
/// it; a server that logged in as a user you made opens what that user can see.
/// </summary>
public class ShareAccess
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly INetworkManager _networkManager;

    public ShareAccess(ILibraryManager libraryManager, IUserManager userManager, INetworkManager networkManager)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _networkManager = networkManager;
    }

    /// <summary>
    /// The file of one item, or a redirect to its owner for an item this server got from its own
    /// friend: video for friends of friends never passes through here. Access is checked on every
    /// request, so unsharing a library or disabling a user works at once.
    /// </summary>
    public ActionResult Open(SharePeer peer, Guid itemId, HttpContext http)
    {
        if (itemId == Guid.Empty || _libraryManager.GetItemById(itemId) is not Video item)
        {
            return new NotFoundResult();
        }

        if (item.IsShortcut)
        {
            return peer.ShareFriendsLibraries
                && (peer.IsKey || UserMayPlay(peer, http) is not null)
                && ReshareRules.TryGetReshareOrigin(item, out var origin)
                && DirectRouter.TryParseStreamPath(item.ShortcutPath, out _, out var originItemId)
                    ? Used(peer, new RedirectResult(DirectLinks.Create(origin, originItemId, DateTimeOffset.UtcNow, reshare: true)))
                    : new NotFoundResult();
        }

        var allowed = peer.IsKey
            ? _libraryManager.GetCollectionFolders(item).Any(library => peer.LibraryIds.Contains(library.Id))
            : UserMayPlay(peer, http) is { } user && item.IsVisibleStandalone(user);
        if (!allowed || string.IsNullOrEmpty(item.Path) || !System.IO.File.Exists(item.Path))
        {
            return new NotFoundResult();
        }

        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Used(peer, new PhysicalFileResult(item.Path, MimeTypes.GetMimeType(item.Path) ?? "application/octet-stream") { EnableRangeProcessing = true });
    }

    /// <summary>Your own items in the libraries a key opens. What came from your friends is left out.</summary>
    public List<RemoteItem> OwnItems(SharePeer key, BaseItemKind kind)
    {
        var jellyshareRoots = JellyshareLibrary.Roots(Plugin.Instance?.Configuration);
        var items = new List<BaseItem>();
        foreach (var libraryId in key.LibraryIds)
        {
            if (_libraryManager.GetItemById(libraryId) is not CollectionFolder)
            {
                continue; // the library is gone; asking for it anyway would search everywhere
            }

            var query = JellyshareLibrary.ReadOnlyQuery(kind);
            query.ParentId = libraryId;
            items.AddRange(_libraryManager.GetItemList(query));
        }

        return items
            .Where(i => i is not Video { IsShortcut: true })
            .Where(i => i.Path is not null && !jellyshareRoots.Any(r => FriendSyncService.IsInside(i.Path, r)))
            .DistinctBy(i => i.Id)
            .Select(ToRemote)
            .ToList();
    }

    /// <summary>
    /// Friends of friends: items from friends who allow passing them on, who can serve direct
    /// links, and that came to this server directly (one step).
    /// </summary>
    public List<RemoteItem> PassedOnItems(BaseItemKind kind) =>
        JellyshareLibrary.Items(_libraryManager, kind)
            .Where(i => kind == BaseItemKind.Series || ReshareRules.TryGetReshareOrigin(i, out _))
            .Select(ToRemote)
            .ToList();

    /// <summary>The kinds of item a friend's server can ask for.</summary>
    public static bool TryParseKind(string? type, out BaseItemKind kind)
    {
        kind = type switch
        {
            "Movie" => BaseItemKind.Movie,
            "Series" => BaseItemKind.Series,
            "Episode" => BaseItemKind.Episode,
            _ => default,
        };
        return type is "Movie" or "Series" or "Episode";
    }

    /// <summary>The ones of these ids that are libraries on this server.</summary>
    public List<Guid> ExistingLibraries(IEnumerable<Guid>? ids) =>
        (ids ?? Enumerable.Empty<Guid>()).Where(id => id != Guid.Empty).Distinct().Where(id => _libraryManager.GetItemById(id) is CollectionFolder).ToList();

    /// <summary>
    /// The user a friend's server logged in as, unless you disabled them or switched off their
    /// playback or remote access in Jellyfin, or it's outside their allowed hours.
    /// </summary>
    private Jellyfin.Database.Implementations.Entities.User? UserMayPlay(SharePeer peer, HttpContext http) =>
        _userManager.GetUserById(peer.UserId) is { } user
        && !user.HasPermission(PermissionKind.IsDisabled)
        && user.HasPermission(PermissionKind.EnableMediaPlayback)
        && (user.HasPermission(PermissionKind.EnableRemoteAccess) || _networkManager.IsInLocalNetwork(http.GetNormalizedRemoteIP()))
        && user.IsParentalScheduleAllowed()
            ? user
            : null;

    private static ActionResult Used(SharePeer peer, ActionResult result)
    {
        var now = DateTime.UtcNow;
        if (peer.LastUsed is null || now - peer.LastUsed.Value > TimeSpan.FromMinutes(10))
        {
            peer.LastUsed = now; // saved with the next config change; display only
        }

        return result;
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
    };
}
