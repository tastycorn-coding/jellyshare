using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Jellyshare.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    // ------------------------------------------------------------ watching friends' libraries

    /// <summary>
    /// Gets or sets the folder Jellyshare writes friends' movies into (empty to skip movies).
    /// Add this folder to a Movies library. Jellyshare owns it: don't put your own files here.
    /// </summary>
    public string LibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the folder Jellyshare writes friends' episodes into (empty to skip shows).
    /// Add it to the same Shows library as your own TV folder, so a show you partly own appears once.
    /// </summary>
    public string ShowsLibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the friends, in priority order: when two friends have the same movie, the first wins.
    /// Your own copy always wins over any friend's.
    /// </summary>
    public List<FriendServer> Friends { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether apps are sent straight to friends who run Jellyshare,
    /// instead of the video passing through this server.
    /// </summary>
    public bool SendAppsDirect { get; set; } = true;

    /// <summary>
    /// Gets or sets app names (as Jellyfin's Dashboard → Devices shows them, comma-separated) that
    /// always relay through this server, for apps that fail to follow direct links.
    /// </summary>
    public string RelayOnlyApps { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether a friend's movies and episodes are hidden while
    /// their server can't be reached, so nothing shows that won't play.
    /// </summary>
    public bool HideOfflineFriends { get; set; } = true;


    /// <summary>
    /// Gets or sets the HMAC key for signing this server's internal stream links. Generated on first run.
    /// </summary>
    public string SigningSecret { get; set; } = string.Empty;

    // ------------------------------------------------------------ sharing your library

    /// <summary>
    /// Gets or sets a value indicating whether friends' servers may send their apps straight here.
    /// </summary>
    public bool AllowDirectLinks { get; set; } = true;

    /// <summary>Gets or sets how long a direct link survives without being played.</summary>
    public int LinkIdleMinutes { get; set; } = 120;

    /// <summary>Gets or sets the hard limit on a direct link's life, however much it is played.</summary>
    public int LinkMaxHours { get; set; } = 24;

    /// <summary>Gets or sets the friends' servers registered to create direct links to this server.</summary>
    public List<SharePeer> Peers { get; set; } = new();

    /// <summary>
    /// Gets or sets this server's address as friends reach it (e.g. its Cloudflare Tunnel hostname),
    /// put into invite codes.
    /// </summary>
    public string PublicUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets invites not used yet.</summary>
    public List<ShareInvite> Invites { get; set; } = new();

    /// <summary>
    /// Gets or sets the users created by invites: friends, who never get friends' media from this
    /// server except as <see cref="Sharing.ReshareRules"/> allows.
    /// </summary>
    public List<Guid> InvitedUserIds { get; set; } = new();
}

/// <summary>
/// An invite code not used yet. The friend's user is only created when they use it, so an unused
/// invite leaves nothing behind.
/// </summary>
public class ShareInvite
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Gets or sets who it's for, as you named them; also their username.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the SHA-256 of the code's token. The token itself is not kept.</summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>Gets or sets the libraries the friend's user may see.</summary>
    public List<Guid> LibraryIds { get; set; } = new();

    public DateTime Created { get; set; } = DateTime.UtcNow;

    public DateTime Expires { get; set; }
}

/// <summary>A friend whose library you watch.</summary>
public class FriendServer
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the friend's server address, e.g. their Cloudflare Tunnel hostname.</summary>
    public string Url { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    /// <summary>Gets or sets the friend-side user id returned at login.</summary>
    public string RemoteUserId { get; set; } = string.Empty;

    /// <summary>Gets or sets the access token from logging in. The password itself is never stored.</summary>
    public string AccessToken { get; set; } = string.Empty;

    /// <summary>Gets or sets an optional Cloudflare Access service token id, if the friend protects their tunnel with Access.</summary>
    public string CfAccessClientId { get; set; } = string.Empty;

    public string CfAccessClientSecret { get; set; } = string.Empty;

    /// <summary>Gets or sets the id the friend's Jellyshare gave this server. Empty if they don't run Jellyshare.</summary>
    public string PeerId { get; set; } = string.Empty;

    /// <summary>Gets or sets the secret for creating direct links to the friend's server.</summary>
    public string PeerSecret { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether this friend's movies and episodes stay out of
    /// "Recently Added" on the home screen.
    /// </summary>
    public bool HideFromNew { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to also import the libraries this friend passes on
    /// from their own friends (when they and those friends allow it).
    /// </summary>
    public bool IncludeFriendsOfFriends { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether this friend lets you pass their library on to your
    /// friends. Set by their server; you can't change it.
    /// </summary>
    public bool AllowsReshare { get; set; }

    /// <summary>Gets or sets whether their server offered friends-of-friends libraries at the last sync.</summary>
    public bool OffersFriendsOfFriends { get; set; }

    public DateTime? LastSync { get; set; }

    /// <summary>Gets or sets when their server stopped answering, or null while it answers.</summary>
    public DateTime? OfflineSince { get; set; }

    public string LastSyncResult { get; set; } = string.Empty;
}

/// <summary>A friend's server that watches your library and may create direct links to it.</summary>
public class SharePeer
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Gets or sets the local user the friend logs in as. Links only open what this user can see.</summary>
    public Guid UserId { get; set; }

    public string UserName { get; set; } = string.Empty;

    /// <summary>Gets or sets the friend server's own name, as it introduced itself.</summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>Gets or sets the friend server's Jellyfin system id, so re-registering replaces the old secret.</summary>
    public string ServerId { get; set; } = string.Empty;

    public string Secret { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether this friend may pass your library on to their own
    /// friends (one step: never further). Off by default.
    /// </summary>
    public bool AllowReshare { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this friend also gets the libraries your other
    /// friends let you pass on. Off by default.
    /// </summary>
    public bool ShareFriendsLibraries { get; set; }

    public DateTime Created { get; set; } = DateTime.UtcNow;

    public DateTime? LastUsed { get; set; }
}
