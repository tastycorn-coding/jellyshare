using System;
using Jellyfin.Plugin.Jellyshare.Sync;
using Xunit;

namespace Jellyshare.Tests;

public class OfflineFriendsTests
{
    private static readonly Guid Lost = Guid.NewGuid();
    private static readonly Guid LostS1 = Guid.NewGuid();
    private static readonly Guid LostS2 = Guid.NewGuid();
    private static readonly Guid Heroes = Guid.NewGuid();
    private static readonly Guid HeroesS1 = Guid.NewGuid();

    [Fact]
    public void Show_and_seasons_hide_only_when_every_episode_is_hidden()
    {
        var hidden = OfflineFriends.HiddenParents(new[]
        {
            // Lost: season 1 all from the offline friend, season 2 partly yours.
            (LostS1, Lost, true),
            (LostS1, Lost, true),
            (LostS2, Lost, true),
            (LostS2, Lost, false),

            // Heroes: all from the offline friend.
            (HeroesS1, Heroes, true),
        });

        Assert.Contains(LostS1, hidden);
        Assert.DoesNotContain(LostS2, hidden);
        Assert.DoesNotContain(Lost, hidden);
        Assert.Contains(HeroesS1, hidden);
        Assert.Contains(Heroes, hidden);
    }

    [Fact]
    public void Episodes_without_a_season_still_count_for_the_show()
    {
        var hidden = OfflineFriends.HiddenParents(new[] { (Guid.Empty, Lost, true), (LostS1, Lost, false) });

        Assert.Empty(hidden);
    }
}
