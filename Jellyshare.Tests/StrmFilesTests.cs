using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Sync;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyshare.Tests;

public sealed class StrmFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jellyshare-test-" + Guid.NewGuid().ToString("N"));
    private readonly StrmFiles _files = new(NullLogger.Instance);
    private readonly FriendFolders _folders;
    private readonly FriendServer _alice = new() { Name = "Alice" };
    private readonly FriendServer _bob = new() { Name = "Bob" };

    public StrmFilesTests()
    {
        Directory.CreateDirectory(_root);
        _folders = new FriendFolders(_files, NullLogger.Instance);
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

    private void Write(ShowPlan plan, ISet<string>? changed = null) =>
        _files.WriteShows(_root, plan, s => Url(s.Friend, s.ItemId), changed ?? new HashSet<string>());

    [Fact]
    public void One_file_per_episode_and_changes_reported_once()
    {
        var changed = new HashSet<string>();
        Write(Plan(("Lost (2004)", Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1")), changed: changed);

        var file = Path.Combine(_root, "Lost (2004)", "Season 01", "Lost S01E01.strm");
        Assert.Equal(Url(_alice, "a1"), File.ReadAllText(file));
        Assert.Equal(new[] { file }, Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories));
        Assert.Single(changed);

        // Same plan again: nothing rewritten, nothing to refresh.
        var again = new HashSet<string>();
        Write(Plan(("Lost (2004)", Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1")), changed: again);
        Assert.Empty(again);
    }

    [Fact]
    public void An_earlier_versions_marker_is_dropped_when_rewritten()
    {
        var show = Directory.CreateDirectory(Path.Combine(_root, "Lost (2004)")).FullName;
        File.WriteAllText(Path.Combine(show, StrmFiles.MarkerFileName), string.Empty);

        Write(Plan(("Lost (2004)", Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1")));

        Assert.False(File.Exists(Path.Combine(show, StrmFiles.MarkerFileName)));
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
    public void Real_video_files_are_never_deleted()
    {
        var mine = Path.Combine(_root, "My Show (2020)", "Season 01");
        Directory.CreateDirectory(mine);
        File.WriteAllText(Path.Combine(mine, "My Show S01E01.mkv"), "video");

        Write(new ShowPlan());
        _files.WriteMovies(_root, new Dictionary<string, MovieSource>(), s => Url(_alice, s.ItemId), new HashSet<string>());

        Assert.True(File.Exists(Path.Combine(mine, "My Show S01E01.mkv")));
    }

    [Fact]
    public void Old_shared_show_folders_are_cleaned_up_but_not_friend_folders()
    {
        var old = Path.Combine(_root, "Lost (2004)");
        Directory.CreateDirectory(Path.Combine(old, "Season 01"));
        File.WriteAllText(Path.Combine(old, StrmFiles.MarkerFileName), string.Empty);
        File.WriteAllText(Path.Combine(old, "Season 01", "Lost S01E01.strm"), "x");
        var alice = _folders.Arrange(_root, new[] { _alice }, out _)[_alice.Id];

        Assert.Single(_files.RemoveOldMarkedFolders(_root));
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(alice));
    }

    [Fact]
    public void Movies_are_written_per_friend_and_removed_when_gone()
    {
        var friendDir = _folders.Arrange(_root, new[] { _alice }, out _)[_alice.Id];
        var changed = new HashSet<string>();
        _files.WriteMovies(friendDir, new Dictionary<string, MovieSource> { ["Heat (1995)"] = new("m1", false), ["Alien (1979)"] = new("m2", false) }, s => Url(_alice, s.ItemId), changed);
        Assert.Equal(2, changed.Count);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(friendDir, "Heat (1995)")));

        _files.WriteMovies(friendDir, new Dictionary<string, MovieSource> { ["Heat (1995)"] = new("m1", false) }, s => Url(_alice, s.ItemId), changed = new HashSet<string>());
        Assert.False(Directory.Exists(Path.Combine(friendDir, "Alien (1979)")));
        Assert.Single(changed); // the removed folder

        // Alice removed as a friend.
        _folders.RemoveOthers(_root, Array.Empty<string>(), new HashSet<string>());
        Assert.False(Directory.Exists(friendDir));
    }

    [Fact]
    public void One_file_the_disk_refuses_doesnt_stop_the_rest()
    {
        File.WriteAllText(Path.Combine(_root, "Heat (1995)"), "a file where the folder should go");

        _files.WriteMovies(_root, new Dictionary<string, MovieSource> { ["Heat (1995)"] = new("m1", false), ["Alien (1979)"] = new("m2", false) }, s => Url(_alice, s.ItemId), new HashSet<string>());
        Assert.True(File.Exists(Path.Combine(_root, "Alien (1979)", "Alien (1979).strm")));

        var season = Path.Combine("Season 01", "x.strm");
        Write(Plan(("Heat (1995)", season, _alice, "a1"), ("Lost (2004)", season, _alice, "a2")));
        Assert.True(File.Exists(Path.Combine(_root, "Lost (2004)", season)));
    }

    [Fact]
    public void Friend_folders_are_named_after_friends()
    {
        var twin = new FriendServer { Name = "Alice" };
        Directory.CreateDirectory(Path.Combine(_root, "Bob")); // yours, not a friend's

        var dirs = _folders.Arrange(_root, new[] { _alice, twin, _bob }, out _);

        Assert.Equal("Alice", Path.GetFileName(dirs[_alice.Id]));
        Assert.Equal("Alice (2)", Path.GetFileName(dirs[twin.Id]));
        Assert.Equal("Bob (2)", Path.GetFileName(dirs[_bob.Id]));
        Assert.True(FriendFolders.TryGetOwner(dirs[twin.Id], out var owner) && owner == twin.Id);
        Assert.False(FriendFolders.TryGetOwner(Path.Combine(_root, "Bob"), out _));
    }

    [Fact]
    public void Renaming_a_friend_renames_their_folder_with_everything_in_it()
    {
        var dir = _folders.Arrange(_root, new[] { _alice }, out _)[_alice.Id];
        _files.WriteMovies(dir, new Dictionary<string, MovieSource> { ["Heat (1995)"] = new("m1", false) }, s => Url(_alice, s.ItemId), new HashSet<string>());

        _alice.Name = "Alice Smith";
        var renamed = _folders.Arrange(_root, new[] { _alice }, out var moved)[_alice.Id];

        Assert.True(moved);
        Assert.Equal("Alice Smith", Path.GetFileName(renamed));
        Assert.False(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(renamed, "Heat (1995)", "Heat (1995).strm")));
    }

    [Fact]
    public void Two_friends_can_swap_names()
    {
        var dirs = _folders.Arrange(_root, new[] { _alice, _bob }, out _);
        File.WriteAllText(Path.Combine(dirs[_alice.Id], "a.strm"), "alice");

        (_alice.Name, _bob.Name) = (_bob.Name, _alice.Name);
        dirs = _folders.Arrange(_root, new[] { _alice, _bob }, out _);

        Assert.Equal("Bob", Path.GetFileName(dirs[_alice.Id]));
        Assert.Equal("alice", File.ReadAllText(Path.Combine(dirs[_alice.Id], "a.strm")));
        Assert.Equal(2, Directory.EnumerateDirectories(_root).Count());
    }

    [Fact]
    public void Earlier_id_named_movie_folders_are_renamed()
    {
        var old = Directory.CreateDirectory(Path.Combine(_root, _alice.Id.ToString("N"))).FullName;
        Directory.CreateDirectory(Path.Combine(old, "Heat (1995)"));

        var dir = _folders.Arrange(_root, new[] { _alice }, out var moved)[_alice.Id];

        Assert.True(moved);
        Assert.Equal("Alice", Path.GetFileName(dir));
        Assert.True(Directory.Exists(Path.Combine(dir, "Heat (1995)")));
    }
}
