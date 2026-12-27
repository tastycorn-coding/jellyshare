using System;
using System.IO;
using System.Text.Json;
using System.Xml.Serialization;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Xunit;

namespace Jellyshare.Tests;

public class ConfigurationTests
{
    [Fact]
    public void Secrets_are_saved_but_never_sent_to_the_settings_page()
    {
        var config = new PluginConfiguration
        {
            SigningSecret = "hush-1",
            Friends = { new FriendServer { Name = "Alice", AccessToken = "hush-2", PeerSecret = "hush-3", CfAccessClientSecret = "hush-4", ShareKey = "hush-6" } },
            Peers = { new SharePeer { ServerName = "Bob's", Secret = "hush-5", LibraryIds = { new Guid(1, 0, 0, new byte[8]) } } },
        };

        var sent = JsonSerializer.Serialize(config);
        Assert.Contains("Alice", sent);
        Assert.DoesNotContain("hush", sent);
        Assert.Contains("\"UsesKey\":true", sent);
        Assert.Contains("\"IsKey\":true", sent);

        var xml = new XmlSerializer(typeof(PluginConfiguration));
        using var file = new StringWriter();
        xml.Serialize(file, config);
        var saved = (PluginConfiguration)xml.Deserialize(new StringReader(file.ToString()))!;
        Assert.Equal("hush-1", saved.SigningSecret);
        Assert.Equal(("hush-2", "hush-3", "hush-4"), (saved.Friends[0].AccessToken, saved.Friends[0].PeerSecret, saved.Friends[0].CfAccessClientSecret));
        Assert.Equal("hush-6", saved.Friends[0].ShareKey);
        Assert.Equal("hush-5", saved.Peers[0].Secret);
        Assert.Equal(new[] { new Guid(1, 0, 0, new byte[8]) }, saved.Peers[0].LibraryIds);
    }
}
