using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Jellyshare.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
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
    /// Gets or sets the HMAC key for signing stream links. Generated on first run.
    /// </summary>
    public string SigningSecret { get; set; } = string.Empty;
}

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

    public bool Enabled { get; set; } = true;

    public DateTime? LastSync { get; set; }

    public string LastSyncResult { get; set; } = string.Empty;
}
