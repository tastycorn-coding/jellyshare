using System.IO;
using Jellyfin.Plugin.Jellyshare.Sync;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyshare.Tests;

public class OneCopyTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Jellyshare", "Movies"));
    private static readonly string[] Roots = { Root };

    [Fact]
    public void Your_own_movies_and_episodes_trigger_a_sync()
    {
        Assert.True(OneCopy.IsYourOwn(new Movie { Path = Path.Combine(Path.GetTempPath(), "Media", "Heat (1995).mkv") }, Roots));
        Assert.True(OneCopy.IsYourOwn(new Episode { Path = Path.Combine(Path.GetTempPath(), "TV", "Lost S01E01.mkv") }, Roots));
    }

    [Fact]
    public void Jellyshares_own_files_never_do()
    {
        // Otherwise every sync would set off the next one.
        Assert.False(OneCopy.IsYourOwn(new Movie { Path = Path.Combine(Root, "x", "Heat (1995).strm") }, Roots));
        Assert.False(OneCopy.IsYourOwn(new Movie { Path = Path.Combine(Path.GetTempPath(), "Elsewhere", "Heat.strm"), IsShortcut = true }, Roots));
        Assert.False(OneCopy.IsYourOwn(new Episode { Path = null }, Roots));
    }
}
