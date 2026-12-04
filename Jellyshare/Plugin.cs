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
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;

        // The signing secret protects stream links; create it once.
        if (string.IsNullOrEmpty(Configuration.SigningSecret))
        {
            Configuration.SigningSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            SaveConfiguration();
        }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Jellyshare";

    public override Guid Id => Guid.Parse("021fc646-f5ff-40e0-8ae5-47244aeee83b");

    public override string Description => "Watch friends' Jellyfin libraries from your own server.";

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
