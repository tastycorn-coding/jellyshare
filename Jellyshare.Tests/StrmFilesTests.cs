using System;
using System.Collections.Generic;
using System.IO;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Sync;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyshare.Tests;

public sealed class StrmFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jellyshare-test-" + Guid.NewGuid().ToString("N"));
    private readonly StrmFiles _files = new(NullLogger.Instance);
    private readonly FriendServer _alice = new() { Name = "Alice" };
    private readonly FriendServer _bob = new() { Name = "Bob" };

    public StrmFilesTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private static string Url(FriendServer friend, string itemId) => SyncPlanner.StrmUrl("http://127.0.0.1:8096", friend, itemId, "secret");

    private static ShowPlan Plan(params (string Show, string Relative, FriendServer Friend, string Item)[] files)
    {
        var plan = new ShowPlan();
        foreach (var f in files)
        {
            plan.TryAdd(f.Show, f.Relative, f.Friend, f.Item);
        }

        return plan;
    }

    private void Write(ShowPlan plan, Func<Guid, bool>? keep = null, ISet<string>? changed = null) =>
        _files.WriteShows(_root, plan, s => Url(s.Friend, s.ItemId), keep ?? (_ => false), changed ?? new HashSet<string>());

    [Fact]
    public void Writes_marked_show_folders_and_reports_changes_once()
    {
        var changed = new HashSet<string>();
        Write(Plan(("Lost (2004)", Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1")), changed: changed);

        var file = Path.Combine(_root, "Lost (2004)", "Season 01", "Lost S01E01.strm");
        Assert.Equal(Url(_alice, "a1"), File.ReadAllText(file));
        Assert.True(File.Exists(Path.Combine(_root, "Lost (2004)", StrmFiles.MarkerFileName)));
        Assert.Single(changed);

        // Same plan again: nothing rewritten, nothing to refresh.
        var again = new HashSet<string>();
        Write(Plan(("Lost (2004)", Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1")), changed: again);
        Assert.Empty(again);
    }

    [Fact]
    public void Unwanted_episodes_and_empty_shows_are_removed()
    {
        Write(Plan(
            ("Lost (2004)", Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1"),
            ("Lost (2004)", Path.Combine("Season 02", "Lost S02E01.strm"), _alice, "a2"),
            ("Heroes (2006)", Path.Combine("Season 01", "Heroes S01E01.strm"), _alice, "h1")));

        Write(Plan(("Lost (2004)", Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1")));

        Assert.True(File.Exists(Path.Combine(_root, "Lost (2004)", "Season 01", "Lost S01E01.strm")));
        Assert.False(Directory.Exists(Path.Combine(_root, "Lost (2004)", "Season 02")));
        Assert.False(Directory.Exists(Path.Combine(_root, "Heroes (2006)")));
    }

    [Fact]
    public void Offline_friends_episodes_are_kept()
    {
        Write(Plan(
            ("Lost (2004)", Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1"),
            ("Lost (2004)", Path.Combine("Season 01", "Lost S01E02.strm"), _bob, "b2")));

        // Bob is offline this time: his file stays; Alice no longer has hers.
        Write(new ShowPlan(), keep: id => id == _bob.Id);

        Assert.False(File.Exists(Path.Combine(_root, "Lost (2004)", "Season 01", "Lost S01E01.strm")));
        Assert.True(File.Exists(Path.Combine(_root, "Lost (2004)", "Season 01", "Lost S01E02.strm")));
    }

    [Fact]
    public void Unmarked_folders_are_never_touched()
    {
        var mine = Path.Combine(_root, "My Show (2020)", "Season 01");
        Directory.CreateDirectory(mine);
        File.WriteAllText(Path.Combine(mine, "My Show S01E01.mkv"), "video");
        File.WriteAllText(Path.Combine(mine, "My Show S01E02.strm"), "http://elsewhere");

        Write(new ShowPlan());

        Assert.True(File.Exists(Path.Combine(mine, "My Show S01E01.mkv")));
        Assert.True(File.Exists(Path.Combine(mine, "My Show S01E02.strm")));
    }

    [Fact]
    public void Old_per_friend_show_layout_is_cleaned_up()
    {
        var old = Path.Combine(_root, Guid.NewGuid().ToString("N"), "Lost (2004)");
        Directory.CreateDirectory(Path.Combine(old, "Season 01"));
        File.WriteAllText(Path.Combine(old, StrmFiles.MarkerFileName), string.Empty);
        File.WriteAllText(Path.Combine(old, "Season 01", "Lost S01E01.strm"), "x");

        Write(new ShowPlan());

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public void Movies_are_written_per_friend_and_removed_when_gone()
    {
        var friendDir = Path.Combine(_root, _alice.Id.ToString("N"));
        var changed = new HashSet<string>();
        _files.WriteMovies(friendDir, new Dictionary<string, MovieSource> { ["Heat (1995)"] = new("m1", false), ["Alien (1979)"] = new("m2", false) }, s => Url(_alice, s.ItemId), changed);
        Assert.Equal(2, changed.Count);

        _files.WriteMovies(friendDir, new Dictionary<string, MovieSource> { ["Heat (1995)"] = new("m1", false) }, s => Url(_alice, s.ItemId), changed = new HashSet<string>());
        Assert.False(Directory.Exists(Path.Combine(friendDir, "Alien (1979)")));
        Assert.Single(changed); // the removed folder

        _files.RemoveDepartedFriends(_root, Array.Empty<FriendServer>(), new HashSet<string>());
        Assert.False(Directory.Exists(friendDir));
    }
}
