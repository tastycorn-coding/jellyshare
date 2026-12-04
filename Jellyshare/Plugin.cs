using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using Jellyfin.Plugin.Jellyshare.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Jellyshare;

/// <summary>
/// Jellyshare: brings friends' Jellyfin libraries into this server.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    private readonly object _configLock = new();

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;

        // The signing secret protects stream links; create it once.
        if (string.IsNullOrEmpty(Configuration.SigningSecret))
        {
            Mutate(c => c.SigningSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Jellyshare";

    public override Guid Id => Guid.Parse("021fc646-f5ff-40e0-8ae5-47244aeee83b");

    public override string Description => "Watch friends' Jellyfin libraries from your own server.";

    /// <summary>
    /// The one way to change and save the configuration. Serialized, so a sync, a friend's server
    /// registering and an admin clicking around can't overwrite each other.
    /// Lists (Friends, Peers) must be replaced, not edited in place, so readers outside the lock
    /// always see a complete list.
    /// </summary>
    public void Mutate(Action<PluginConfiguration> change)
    {
        lock (_configLock)
        {
            change(Configuration);
            SaveConfiguration();
        }
    }

    /// <summary>
    /// Called when the settings page saves through Jellyfin's generic plugin-configuration API.
    /// Only the fields on that page are taken; friends, registrations, logins and secrets are kept,
    /// because the page's copy may be older than what the server has since changed.
    /// </summary>
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration is not PluginConfiguration incoming)
        {
            return;
        }

        Mutate(c =>
        {
            c.LibraryPath = incoming.LibraryPath ?? string.Empty;
            c.ShowsLibraryPath = incoming.ShowsLibraryPath ?? string.Empty;
            c.SendAppsDirect = incoming.SendAppsDirect;
            c.RelayOnlyApps = incoming.RelayOnlyApps ?? string.Empty;
            c.HideOfflineFriends = incoming.HideOfflineFriends;
            c.PublicUrl = (incoming.PublicUrl ?? string.Empty).Trim().TrimEnd('/');
            c.AllowDirectLinks = incoming.AllowDirectLinks;
            c.LinkIdleMinutes = Math.Max(5, incoming.LinkIdleMinutes);
            c.LinkMaxHours = Math.Max(1, incoming.LinkMaxHours);
        });
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.configPage.html", GetType().Namespace),
            },
        };
    }
}
