using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sync;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyshare.Tests;

public sealed class SubtitleFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jellyshare-subs-" + Guid.NewGuid().ToString("N"));
    private readonly SubtitleFiles _subs = new(NullLogger.Instance);
    private readonly FriendServer _alice = new() { Name = "Alice" };
    private readonly FriendServer _bob = new() { Name = "Bob" };

    public SubtitleFilesTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private static RemoteStream Sub(int index, string codec = "srt", string? lang = "eng", bool forced = false, bool sdh = false, string? title = null, bool external = true) => new()
    {
        Type = "Subtitle",
        Index = index,
        Codec = codec,
        Language = lang,
        IsForced = forced,
        IsHearingImpaired = sdh,
        Title = title,
        IsExternal = external,
    };

    private Dictionary<string, SubtitleSource> Wanted(string strmRelative, FriendServer friend, string itemId, params RemoteStream[] subs)
    {
        var wanted = new Dictionary<string, SubtitleSource>(StringComparer.OrdinalIgnoreCase);
        SubtitleFiles.AddWanted(wanted, strmRelative, friend, itemId, false, subs);
        return wanted;
    }

    /// <summary>Reconciles, then "downloads" each file with its source key as content.</summary>
    private List<SubtitleDownload> Sync(Dictionary<string, SubtitleSource> wanted, Func<Guid, bool>? keep = null, ISet<string>? changed = null)
    {
        var work = _subs.Reconcile(_root, wanted, keep ?? (_ => false), changed ?? new HashSet<string>());
        foreach (var d in work)
        {
            SubtitleFiles.Write(d, System.Text.Encoding.UTF8.GetBytes(d.Source.Key));
        }

        _subs.Record(work);
        return work;
    }

    [Fact]
    public void Names_follow_jellyfins_sidecar_convention()
    {
        var names = SubtitleFiles.Suffixes(new[]
        {
            Sub(3, "subrip", "eng"),
            Sub(4, "ass", "fre", forced: true),
            Sub(5, "srt", "eng", sdh: true, title: "Commentary v1.2"),
            Sub(6, "srt", "eng"),
            Sub(7, "srt", "und"),
            Sub(8, "webvtt", null),
            Sub(9, "PGSSUB", "eng"),
        }).Select(n => n.Suffix).ToList();

        Assert.Equal(new[] { ".eng.srt", ".fre.forced.ass", ".Commentary v1 2.eng.sdh.srt", ".eng.2.srt", ".srt", ".vtt" }, names);
    }

    [Fact]
    public void Only_separate_text_subtitles_are_copied()
    {
        var item = new RemoteItem
        {
            MediaStreams = new List<RemoteStream>
            {
                new() { Type = "Video", Index = 0, Codec = "h264" },
                Sub(1, external: false),
                Sub(2, codec: "sup"),
                Sub(3),
            },
        };

        Assert.Equal(3, Assert.Single(item.ExternalSubtitles()).Index);
        Assert.Empty(new RemoteItem().ExternalSubtitles());
    }

    [Fact]
    public void Planner_passes_subtitles_on_with_the_movie()
    {
        var movie = new RemoteItem { Id = "m1", Name = "Heat", ProductionYear = 1995, MediaStreams = new List<RemoteStream> { Sub(2) } };
        var wanted = new Dictionary<string, MovieSource>();
        SyncPlanner.PlanMovies(new[] { movie }, new HashSet<string>(), wanted, out _);

        Assert.Equal(2, Assert.Single(Assert.Single(wanted).Value.Subtitles!).Index);
    }

    [Fact]
    public void Fetches_once_then_keeps_files()
    {
        var wanted = Wanted(Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1", Sub(2), Sub(3, lang: "spa"));

        var first = Sync(wanted);
        Assert.Equal(2, first.Count);
        Assert.True(File.Exists(Path.Combine(_root, "Season 01", "Lost S01E01.eng.srt")));
        Assert.True(File.Exists(Path.Combine(_root, "Season 01", "Lost S01E01.spa.srt")));

        var changed = new HashSet<string>();
        Assert.Empty(Sync(wanted, changed: changed));
        Assert.Empty(changed);
    }

    [Fact]
    public void Unwanted_files_are_removed_with_empty_season_folders()
    {
        Sync(Wanted(Path.Combine("Season 02", "Lost S02E01.strm"), _alice, "a2", Sub(2)));

        var changed = new HashSet<string>();
        Sync(new Dictionary<string, SubtitleSource>(), changed: changed);

        Assert.False(Directory.Exists(Path.Combine(_root, "Season 02")));
        Assert.False(File.Exists(Path.Combine(_root, SubtitleFiles.ManifestFileName)));
        Assert.Single(changed);
    }

    [Fact]
    public void Files_jellyshare_did_not_write_are_never_touched()
    {
        var own = Path.Combine(_root, "Heat (1995).eng.srt");
        File.WriteAllText(own, "mine");

        // Wanted under the same name: not downloaded over it.
        Assert.Empty(Sync(Wanted("Heat (1995).strm", _alice, "m1", Sub(2))));

        // No longer wanted: not deleted either.
        Sync(new Dictionary<string, SubtitleSource>());
        Assert.Equal("mine", File.ReadAllText(own));
    }

    [Fact]
    public void A_new_source_replaces_the_file()
    {
        Sync(Wanted("Heat (1995).strm", _alice, "m1", Sub(2)));

        // Bob's copy now plays instead (Alice removed hers, or Bob moved up).
        var work = Sync(Wanted("Heat (1995).strm", _bob, "b1", Sub(5)));

        Assert.Single(work);
        Assert.Contains("/b1/5/", File.ReadAllText(Path.Combine(_root, "Heat (1995).eng.srt")), StringComparison.Ordinal);
    }

    [Fact]
    public void Offline_friends_subtitles_are_kept()
    {
        var wanted = Wanted(Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1", Sub(2));
        foreach (var (k, v) in Wanted(Path.Combine("Season 01", "Lost S01E02.strm"), _bob, "b2", Sub(2)))
        {
            wanted[k] = v;
        }

        Sync(wanted);

        // Bob is unreachable this sync, so his episode isn't planned, but its .strm stays: so do its subtitles.
        Sync(Wanted(Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1", Sub(2)), keep: id => id == _bob.Id);
        Assert.True(File.Exists(Path.Combine(_root, "Season 01", "Lost S01E02.eng.srt")));

        // Back online without that episode: removed.
        Sync(Wanted(Path.Combine("Season 01", "Lost S01E01.strm"), _alice, "a1", Sub(2)));
        Assert.False(File.Exists(Path.Combine(_root, "Season 01", "Lost S01E02.eng.srt")));
    }

    [Fact]
    public void A_deleted_file_is_fetched_again()
    {
        var wanted = Wanted("Heat (1995).strm", _alice, "m1", Sub(2));
        Sync(wanted);
        File.Delete(Path.Combine(_root, "Heat (1995).eng.srt"));

        Assert.Single(Sync(wanted));
    }
}
