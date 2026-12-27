using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sync;
using Xunit;

namespace Jellyshare.Tests;

public class SyncPlannerTests
{
    private static readonly FriendServer Alice = new() { Name = "Alice" };
    private static readonly FriendServer Bob = new() { Name = "Bob" };

    private static RemoteItem Movie(string id, string name, int year, string? tmdb = null, string? imdb = null)
    {
        var ids = new Dictionary<string, string>();
        if (tmdb is not null)
        {
            ids["Tmdb"] = tmdb;
        }

        if (imdb is not null)
        {
            ids["Imdb"] = imdb;
        }

        return new RemoteItem { Id = id, Name = name, ProductionYear = year, ProviderIds = ids, LocationType = "FileSystem" };
    }

    private static RemoteItem Show(string id, string name, string? tvdb = null, string? tmdb = null) => new()
    {
        Id = id,
        Name = name,
        ProductionYear = 2008,
        ProviderIds = new Dictionary<string, string>(
            new[] { ("Tvdb", tvdb), ("Tmdb", tmdb) }
                .Where(p => p.Item2 is not null)
                .Select(p => new KeyValuePair<string, string>(p.Item1, p.Item2!))),
    };

    private static RemoteItem Ep(string id, string seriesId, int season, int episode, int? end = null, string location = "FileSystem") => new()
    {
        Id = id,
        SeriesId = seriesId,
        ParentIndexNumber = season,
        IndexNumber = episode,
        IndexNumberEnd = end,
        LocationType = location,
    };

    private static Dictionary<string, MovieSource> PlanMovies(IEnumerable<RemoteItem> movies, HashSet<string> claimed, out int dups, bool viaFriend = false)
    {
        var wanted = new Dictionary<string, MovieSource>(StringComparer.OrdinalIgnoreCase);
        SyncPlanner.PlanMovies(movies, claimed, wanted, out dups, viaFriend);
        return wanted;
    }

    // ---------------------------------------------------------------- movies

    [Fact]
    public void Movies_you_own_are_skipped()
    {
        var claimed = new HashSet<string>(SyncPlanner.TitleKeys("603", null, null, "The Matrix", 1999));
        var wanted = PlanMovies(new[] { Movie("a1", "The Matrix", 1999, tmdb: "603"), Movie("a2", "Heat", 1995, tmdb: "949") }, claimed, out var dups);

        Assert.Equal(1, dups);
        Assert.Equal(new[] { "a2" }, wanted.Values.Select(v => v.ItemId));
    }

    [Fact]
    public void Higher_friend_wins_a_movie_matched_by_any_id()
    {
        var claimed = new HashSet<string>();
        var alice = PlanMovies(new[] { Movie("a1", "Heat", 1995, tmdb: "949") }, claimed, out _);
        var bob = PlanMovies(new[] { Movie("b1", "Heat", 1995, tmdb: "949", imdb: "tt0113277") }, claimed, out var dups);

        Assert.Single(alice);
        Assert.Empty(bob);
        Assert.Equal(1, dups);
    }

    [Fact]
    public void Movie_folder_carries_the_tmdb_tag()
    {
        var wanted = PlanMovies(new[] { Movie("a1", "Heat", 1995, tmdb: "949") }, new HashSet<string>(), out _);
        Assert.Equal("Heat (1995) [tmdbid-949]", wanted.Keys.Single());
    }

    [Fact]
    public void Missing_and_strm_items_are_skipped()
    {
        var missing = Movie("a1", "Heat", 1995, tmdb: "949");
        missing.LocationType = "Virtual";
        var theirStrm = Movie("a2", "Alien", 1979, tmdb: "348");
        theirStrm.Path = "/media/Jellyshare/Alien.strm";

        var wanted = PlanMovies(new[] { missing, theirStrm }, new HashSet<string>(), out _);
        Assert.Empty(wanted);
    }

    // ---------------------------------------------------------------- shows

    [Fact]
    public void Friend_fills_only_the_episodes_you_are_missing()
    {
        var seriesKeys = SyncPlanner.TitleKeys(null, null, "81189", "Breaking Bad", 2008);
        var claimed = new HashSet<string>(SyncPlanner.EpisodeKeys(seriesKeys, 1, 1, null, null, null)
            .Concat(SyncPlanner.EpisodeKeys(seriesKeys, 1, 2, null, null, null)));

        var plan = new ShowPlan();
        var added = SyncPlanner.PlanEpisodes(
            new[] { Show("s", "Breaking Bad", tvdb: "81189") },
            new[] { Ep("e1", "s", 1, 1), Ep("e2", "s", 1, 2), Ep("e3", "s", 1, 3), Ep("e4", "s", 2, 1) },
            claimed,
            Alice,
            plan,
            out var dups);

        Assert.Equal(2, added);
        Assert.Equal(2, dups);
        var files = plan.Shows["Breaking Bad (2008) [tvdbid-81189]"];
        Assert.Equal(
            new[] { Path.Combine("Season 01", "Breaking Bad S01E03.strm"), Path.Combine("Season 02", "Breaking Bad S02E01.strm") },
            files.Keys.OrderBy(k => k));
    }

    [Fact]
    public void Two_friends_fill_gaps_in_priority_order()
    {
        var claimed = new HashSet<string>();
        var plan = new ShowPlan();

        SyncPlanner.PlanEpisodes(new[] { Show("s", "Lost", tvdb: "73739") }, new[] { Ep("a1", "s", 1, 1) }, claimed, Alice, plan, out _);
        SyncPlanner.PlanEpisodes(new[] { Show("t", "Lost", tvdb: "73739") }, new[] { Ep("b1", "t", 1, 1), Ep("b2", "t", 1, 2) }, claimed, Bob, plan, out var bobDups);

        var files = plan.Shows.Single().Value;
        Assert.Equal(1, bobDups);
        Assert.Equal(Alice, files[Path.Combine("Season 01", "Lost S01E01.strm")].Friend);
        Assert.Equal(Bob, files[Path.Combine("Season 01", "Lost S01E02.strm")].Friend);
    }

    [Fact]
    public void Friends_tagging_a_show_differently_share_one_folder()
    {
        var claimed = new HashSet<string>();
        var plan = new ShowPlan();

        // Alice's server knows TVDB and TMDB; Bob's only TMDB.
        SyncPlanner.PlanEpisodes(new[] { Show("s", "Lost", tvdb: "73739", tmdb: "4607") }, new[] { Ep("a1", "s", 1, 1) }, claimed, Alice, plan, out _);
        SyncPlanner.PlanEpisodes(new[] { Show("t", "Lost", tmdb: "4607") }, new[] { Ep("b2", "t", 1, 2) }, claimed, Bob, plan, out _);

        Assert.Single(plan.Shows);
        Assert.Equal(2, plan.Shows.Single().Value.Count);
    }

    [Fact]
    public void Double_episode_blocks_both_halves()
    {
        var claimed = new HashSet<string>();
        var plan = new ShowPlan();

        SyncPlanner.PlanEpisodes(new[] { Show("s", "Lost", tvdb: "73739") }, new[] { Ep("a1", "s", 1, 1, end: 2) }, claimed, Alice, plan, out _);
        var added = SyncPlanner.PlanEpisodes(new[] { Show("t", "Lost", tvdb: "73739") }, new[] { Ep("b1", "t", 1, 1), Ep("b2", "t", 1, 2), Ep("b3", "t", 1, 3) }, claimed, Bob, plan, out var dups);

        Assert.Equal(1, added);
        Assert.Equal(2, dups);
        Assert.Contains(Path.Combine("Season 01", "Lost S01E01-E02.strm"), plan.Shows.Single().Value.Keys);
    }

    [Fact]
    public void Specials_and_missing_episodes()
    {
        var plan = new ShowPlan();
        var added = SyncPlanner.PlanEpisodes(
            new[] { Show("s", "Lost", tvdb: "73739") },
            new[] { Ep("e0", "s", 0, 1), Ep("e9", "s", 1, 9, location: "Virtual") },
            new HashSet<string>(),
            Alice,
            plan,
            out _);

        Assert.Equal(1, added);
        Assert.Contains(Path.Combine("Specials", "Lost S00E01.strm"), plan.Shows.Single().Value.Keys);
    }

    // ---------------------------------------------------------------- odd or hostile answers

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(20231201)] // a date read as an episode number
    public void An_absurd_episode_range_counts_as_one_episode(int end)
    {
        var plan = new ShowPlan();
        var claimed = new HashSet<string>();
        SyncPlanner.PlanEpisodes(new[] { Show("s", "Lost", tvdb: "73739") }, new[] { Ep("e1", "s", 1, 1, end) }, claimed, Alice, plan, out _);

        Assert.Contains(Path.Combine("Season 01", "Lost S01E01.strm"), plan.Shows.Single().Value.Keys);
        Assert.Single(claimed);
    }

    [Fact]
    public void An_absurd_range_from_a_negative_number_ends_too()
    {
        Assert.Single(SyncPlanner.EpisodeKeys(new List<string> { "tvdb:1" }, 1, int.MinValue, int.MaxValue, null, null));
    }

    [Theory]
    [InlineData("..", "Untitled")]
    [InlineData(". .", "Untitled")]
    [InlineData(".. ..", "Untitled")]
    [InlineData("  ", "Untitled")]
    [InlineData(null, "Untitled")]
    [InlineData("AC/DC: Live", "AC DC  Live")]
    [InlineData("Mr. Robot", "Mr. Robot")]
    public void Titles_become_safe_file_names(string? title, string expected)
    {
        if (OperatingSystem.IsWindows() || title?.Contains(':') != true)
        {
            Assert.Equal(expected, SyncPlanner.SafeName(title));
        }
    }

    [Fact]
    public void Endless_titles_and_ids_still_fit_in_a_file_name()
    {
        var movie = Movie("a1", new string('x', 5000), 1999, tmdb: new string('9', 5000));
        var folder = PlanMovies(new[] { movie }, new HashSet<string>(), out _).Keys.Single();
        Assert.True((folder + ".strm").Length <= 255);

        // Cut between characters, not through one (this emoji is two chars).
        Assert.False(char.IsHighSurrogate(SyncPlanner.SafeName("x" + string.Concat(Enumerable.Repeat("\U0001F600", 200)))[^1]));
    }
}
