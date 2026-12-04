using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Sharing;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Api;

/// <summary>
/// Inviting a friend: you pick libraries and get a code; their Jellyshare redeems it, which
/// creates a user for them here that sees only those libraries. Nobody makes a user or sends a
/// password by hand.
/// </summary>
[ApiController]
[Route("Jellyshare")]
public class InviteController : ControllerBase
{
    private const string InvalidCode = "This invite code is not valid. It may have been used already, cancelled or expired (codes last 7 days).";

    private static readonly TimeSpan InviteLifetime = TimeSpan.FromDays(7);

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IServerApplicationHost _appHost;
    private readonly ISessionManager _sessionManager;
    private readonly ILogger<InviteController> _logger;

    public InviteController(ILibraryManager libraryManager, IUserManager userManager, IServerApplicationHost appHost, ISessionManager sessionManager, ILogger<InviteController> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _sessionManager = sessionManager;
        _appHost = appHost;
        _logger = logger;
    }

    private static string Trim(string path) => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));

    private static List<string> JellyshareRoots()
    {
        var config = Plugin.Instance!.Configuration;
        return new[] { config.LibraryPath, config.ShowsLibraryPath }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Trim(p.Trim()))
            .ToList();
    }

    /// <summary>Your libraries, to choose what an invite shares. Jellyshare's own folders are left out.</summary>
    [HttpGet("Libraries")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> Libraries()
    {
        var config = Plugin.Instance!.Configuration;
        var ours = new[] { config.LibraryPath, config.ShowsLibraryPath }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(p.Trim())))
            .ToList();

        return Ok(_libraryManager.GetVirtualFolders()
            .Select(f => new
            {
                Id = f.ItemId,
                f.Name,

                // Only Jellyshare's folders: friends' media, which an invite can't share.
                OnlyFriends = f.Locations.Length > 0 && f.Locations.All(l => ours.Any(o => string.Equals(System.IO.Path.TrimEndingDirectorySeparator(l), o, StringComparison.OrdinalIgnoreCase))),
            })
            .ToList());
    }

    /// <summary>Creates an invite code. The friend's user is created when they use it.</summary>
    [HttpPost("Invites")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> CreateInvite([FromBody] CreateInviteRequest body)
    {
        var plugin = Plugin.Instance!;
        var url = (body.ServerUrl ?? plugin.Configuration.PublicUrl).Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !InviteCodes.IsSafeAddress(uri))
        {
            return BadRequest("Enter your server's address as friends reach it, starting with https:// (plain http only works for an address on your own network).");
        }

        var libraries = (body.LibraryIds ?? new List<Guid>()).Distinct().ToList();
        var folders = _libraryManager.GetVirtualFolders()
            .Where(f => Guid.TryParse(f.ItemId, out _))
            .ToDictionary(f => Guid.Parse(f.ItemId));
        if (libraries.Count == 0 || libraries.Any(id => !folders.ContainsKey(id)))
        {
            return BadRequest("Choose at least one library to share.");
        }

        // Friends' media is only ever passed on under the friends-of-friends rules, never by
        // sharing the library it sits in.
        var ours = JellyshareRoots();
        if (libraries.Any(id => folders[id].Locations.Any(l => ours.Any(o => Sync.FriendSyncService.IsInside(o, Trim(l)) || Sync.FriendSyncService.IsInside(Trim(l), o)))))
        {
            return BadRequest("A library holding Jellyshare's folders can't be shared: it contains friends' movies and shows. Friends of friends get those only if both you and the owner allow it.");
        }

        var token = InviteCodes.NewToken();
        var invite = new ShareInvite
        {
            Name = string.IsNullOrWhiteSpace(body.Name) ? "friend" : body.Name.Trim(),
            TokenHash = InviteCodes.Hash(token),
            LibraryIds = libraries,
            Expires = DateTime.UtcNow + InviteLifetime,
        };

        plugin.Mutate(c =>
        {
            c.PublicUrl = url;
            c.Invites = c.Invites.Where(i => i.Expires > DateTime.UtcNow).Append(invite).ToList();
        });

        return Ok(new { invite.Id, Code = InviteCodes.Create(url, token), invite.Expires });
    }

    /// <summary>Cancels an invite not used yet.</summary>
    [HttpDelete("Invites/{id}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult CancelInvite([FromRoute] Guid id)
    {
        Plugin.Instance!.Mutate(c => c.Invites = c.Invites.Where(i => i.Id != id).ToList());
        return NoContent();
    }

    /// <summary>
    /// Called by the invited friend's Jellyshare, without a login: the code is the proof. Creates
    /// their user (hidden from the login screen, not an administrator, only the chosen libraries)
    /// with a random password and returns it once; their Jellyshare logs in with it and doesn't
    /// keep it. Each code works once.
    /// </summary>
    [HttpPost("Invite/Redeem")]
    [AllowAnonymous]
    public async Task<ActionResult<object>> Redeem([FromBody] RedeemInviteRequest body)
    {
        var plugin = Plugin.Instance!;
        var hash = Convert.FromHexString(InviteCodes.Hash(body.Token ?? string.Empty));
        bool Matches(ShareInvite i) => i.Expires > DateTime.UtcNow
            && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(i.TokenHash), hash);

        // Anyone can call this: look first, so wrong codes never cause a config write.
        if (!plugin.Configuration.Invites.Any(Matches))
        {
            return NotFound(InvalidCode);
        }

        // Claimed under the config lock, so a code can't be used twice at once.
        ShareInvite? invite = null;
        plugin.Mutate(c =>
        {
            invite = c.Invites.FirstOrDefault(Matches);
            if (invite is not null)
            {
                c.Invites = c.Invites.Where(i => i.Id != invite.Id).ToList();
            }
        });

        if (invite is null)
        {
            return NotFound(InvalidCode);
        }

        var userName = InviteCodes.UserName(invite.Name, n => _userManager.GetUserByName(n) is not null);
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        Jellyfin.Database.Implementations.Entities.User? user = null;
        try
        {
            user = await _userManager.CreateUserAsync(userName).ConfigureAwait(false);

            // A new user starts with no password and every library: restrict it before it gets a
            // password, then sign out anything that logged in as it in between.
            var policy = _userManager.GetUserDto(user).Policy;
            policy.IsAdministrator = false;
            policy.IsHidden = true;
            policy.EnableAllFolders = false;
            policy.EnabledFolders = invite.LibraryIds.ToArray();
            policy.EnableAllChannels = false;
            policy.EnabledChannels = Array.Empty<Guid>();
            policy.EnableContentDeletion = false;
            policy.EnableLiveTvAccess = false;
            policy.EnableLiveTvManagement = false;
            policy.EnableRemoteAccess = true;
            await _userManager.UpdatePolicyAsync(user.Id, policy).ConfigureAwait(false);
            await _userManager.ChangePassword(user.Id, password).ConfigureAwait(false);
            await _sessionManager.RevokeUserTokens(user.Id, null).ConfigureAwait(false);
            var createdId = user.Id;
            plugin.Mutate(c => c.InvitedUserIds = c.InvitedUserIds.Append(createdId).Distinct().ToList());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Jellyshare: could not create the user for {Name}'s invite", invite.Name);
            if (user is not null)
            {
                await _userManager.DeleteUserAsync(user.Id).ConfigureAwait(false);
            }

            // Give the code back, so the friend can try again.
            plugin.Mutate(c => c.Invites = c.Invites.Append(invite).ToList());
            return StatusCode(StatusCodes.Status500InternalServerError, "Their server could not create your user. Try the code again later.");
        }

        _logger.LogInformation(
            "Jellyshare: invite for {Name} used by {Server}; created user {User}",
            invite.Name,
            InviteCodes.ForLog(body.ServerName),
            userName);

        return Ok(new { UserName = userName, Password = password, ServerName = _appHost.FriendlyName });
    }
}

public class CreateInviteRequest
{
    public string? Name { get; set; }

    /// <summary>Gets or sets this server's public address; saved for next time.</summary>
    public string? ServerUrl { get; set; }

    public List<Guid>? LibraryIds { get; set; }
}

public class RedeemInviteRequest
{
    public string? Token { get; set; }

    /// <summary>Gets or sets the redeeming server's name, for the log.</summary>
    public string? ServerName { get; set; }
}
