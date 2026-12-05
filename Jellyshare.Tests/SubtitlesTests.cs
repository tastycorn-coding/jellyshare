using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Jellyshare.Configuration;
using Jellyfin.Plugin.Jellyshare.Remote;
using Jellyfin.Plugin.Jellyshare.Sharing;
using Jellyfin.Plugin.Jellyshare.Sync;
using MediaBrowser.Model.Dlna;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyshare.Tests;

public sealed class SubtitlesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jellyshare-subs-" + Guid.NewGuid().ToString("N"));
    private readonly FriendServer _alice = new() { Name = "Alice" };

    public SubtitlesTests()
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

    private string Url(bool via, params RemoteStream[] subs) =>
        SyncPlanner.StrmUrl("http://127.0.0.1:8096", _alice, "abc", "secret", via, subs);

    [Fact]
    public void Subtitles_travel_inside_the_strm_address()
    {
        var url = Url(false, Sub(3, "subrip", "eng"), Sub(4, "ass", "fre", forced: true), Sub(5, "srt", "eng", sdh: true, title: "Commentary"), Sub(9, "PGSSUB"));

        var back = StrmSubtitles.Read(url);
        Assert.Equal(new[] { 3, 4, 5 }, back.Select(s => s.Index));
        Assert.Equal(new[] { "srt", "ass", "srt" }, back.Select(s => s.Codec));
        Assert.True(back[1].IsForced);
        Assert.True(back[2].IsHearingImpaired);
        Assert.Equal("Commentary", back[2].Title);
        Assert.Equal("fre", back[1].Language);
    }

    [Fact]
    public void The_address_still_reads_as_a_stream_with_or_without_subtitles()
    {
        foreach (var url in new[] { Url(false), Url(true, Sub(2)), Url(false, Sub(2)) })
        {
            Assert.True(DirectRouter.TryParseStreamPath(url, out var friendId, out var itemId));
            Assert.Equal(_alice.Id, friendId);
            Assert.Equal("abc", itemId);
        }

        Assert.DoesNotContain(StrmSubtitles.ParamName + "=", Url(false), StringComparison.Ordinal);
        Assert.Contains(ReshareRules.ViaFriendFlag, Url(true, Sub(2)), StringComparison.Ordinal);
    }

    [Fact]
    public void Url_safe_and_garbage_reads_as_none()
    {
        var url = Url(false, Sub(2, title: new string('?', 200)));
        var query = url[(url.IndexOf('?', StringComparison.Ordinal) + 1)..];
        Assert.DoesNotContain('+', query);
        Assert.DoesNotContain('/', query);
        Assert.Equal(80, StrmSubtitles.Read(url).Single().Title!.Length);

        Assert.Empty(StrmSubtitles.Read("http://x/Jellyshare/Stream/a/b?sig=1&subs=%%%"));
        Assert.Empty(StrmSubtitles.Read("http://x/Jellyshare/Stream/a/b?sig=1&subs=bm90IGpzb24"));
        Assert.Empty(StrmSubtitles.Read(null));
    }

    [Fact]
    public void Text_subtitles_in_files_and_inside_the_video_are_listed_but_not_images()
    {
        var item = new RemoteItem
        {
            MediaStreams = new List<RemoteStream>
            {
                new() { Type = "Video", Index = 0, Codec = "h264" },
                Sub(1, external: false),
                Sub(2, codec: "PGSSUB", external: false),
                Sub(3),
                Sub(4, codec: "mov_text", external: false),
            },
        };

        Assert.Equal(new[] { 1, 3, 4 }, item.TextSubtitles().Select(s => s.Index));
        Assert.Empty(new RemoteItem().TextSubtitles());
    }

    [Fact]
    public void Whether_a_subtitle_is_inside_the_video_survives_the_strm()
    {
        var back = StrmSubtitles.Read(Url(false, Sub(0), Sub(3, external: false)));

        Assert.True(back.Single(s => s.Index == 0).IsExternal);
        Assert.False(back.Single(s => s.Index == 3).IsExternal);

        // Written by 0.2.2/0.2.3, which listed only separate files: still read as separate.
        Assert.True(StrmSubtitles.Read("http://x/Jellyshare/Stream/a/b?sig=1&subs=W3siQyI6InNydCIsIkwiOiJlbmcifV0").Single().IsExternal);
    }

    [Fact]
    public void Planner_passes_subtitles_on_with_the_movie()
    {
        var movie = new RemoteItem { Id = "m1", Name = "Heat", ProductionYear = 1995, MediaStreams = new List<RemoteStream> { Sub(2) } };
        var wanted = new Dictionary<string, MovieSource>();
        SyncPlanner.PlanMovies(new[] { movie }, new HashSet<string>(), wanted, out _);

        Assert.Equal(2, Assert.Single(Assert.Single(wanted).Value.Subtitles!).Index);
    }

    private static MediaBrowser.Model.Entities.MediaStream Local(int index, string codec, bool external = false) => new()
    {
        Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle,
        Index = index,
        Codec = codec,
        IsExternal = external,
    };

    [Fact]
    public void Jellyfins_numbers_for_subtitles_inside_the_video_map_to_the_friends()
    {
        // Here: video 0, audio 1, subtitles 2 (srt), 3 (PGS), 4 (srt). The friend numbers its
        // separate file first, so the same subtitles are 3 and 5 there.
        var local = new[]
        {
            new MediaBrowser.Model.Entities.MediaStream { Type = MediaBrowser.Model.Entities.MediaStreamType.Video, Index = 0 },
            Local(2, "subrip"),
            Local(3, "PGSSUB"),
            Local(4, "subrip"),
        };
        var listed = new[] { Sub(0), Sub(3, external: false), Sub(5, external: false) };

        Assert.Equal(3, StrmSubtitles.FriendIndexForInside(local, listed, 2));
        Assert.Equal(5, StrmSubtitles.FriendIndexForInside(local, listed, 4));
        Assert.Null(StrmSubtitles.FriendIndexForInside(local, listed, 3)); // image: Jellyfin's
        Assert.Null(StrmSubtitles.FriendIndexForInside(local, listed, 0));

        // Lists that don't line up (the file changed since the sync): leave it to Jellyfin.
        Assert.Null(StrmSubtitles.FriendIndexForInside(local, new[] { Sub(3, external: false) }, 2));
    }

    private static SubtitleProfile External(string format) => new() { Format = format, Method = SubtitleDeliveryMethod.External };

    [Fact]
    public void Format_follows_what_the_app_takes()
    {
        Assert.Equal("vtt", StrmSubtitles.FormatFor("srt", null));
        Assert.Equal("srt", StrmSubtitles.FormatFor("srt", new[] { External("vtt"), External("srt") }));
        Assert.Equal("vtt", StrmSubtitles.FormatFor("srt", new[] { External("vtt"), External("ass") }));
        Assert.Equal("ssa", StrmSubtitles.FormatFor("ass", new[] { External("vtt"), External("ssa") }));
        Assert.Equal("srt", StrmSubtitles.FormatFor("ass", new[] { External("srt") }));

        // Burn-in or embed-only profiles don't count; an unknown format is never offered.
        var odd = new[] { new SubtitleProfile { Format = "srt", Method = SubtitleDeliveryMethod.Encode }, External("pgs") };
        Assert.Equal("vtt", StrmSubtitles.FormatFor("srt", odd));
    }

    [Fact]
    public void Subtitle_addresses_are_signed_per_item_and_index()
    {
        var item = Guid.NewGuid();
        var sig = StrmSubtitles.Sign("secret", item, 10002);

        Assert.True(StrmSubtitles.Verify("secret", item, 10002, sig));
        Assert.False(StrmSubtitles.Verify("secret", item, 10003, sig));
        Assert.False(StrmSubtitles.Verify("secret", Guid.NewGuid(), 10002, sig));
        Assert.False(StrmSubtitles.Verify("other", item, 10002, sig));
        Assert.False(StrmSubtitles.Verify("secret", item, 10002, null));
    }

    [Fact]
    public void Downloaded_files_from_earlier_versions_are_removed_and_nothing_else()
    {
        var season = Directory.CreateDirectory(Path.Combine(_root, "Lost", "Season 01")).FullName;
        File.WriteAllText(Path.Combine(season, "Lost S01E01.eng.srt"), "old");
        File.WriteAllText(Path.Combine(season, "Lost S01E01.fre.srt"), "mine");
        File.WriteAllText(Path.Combine(_root, "outside.srt"), "outside");
        File.WriteAllLines(Path.Combine(_root, "Lost", SubtitleFiles.ManifestFileName), new[]
        {
            Path.Combine("Season 01", "Lost S01E01.eng.srt") + "\tkey",
            Path.Combine("..", "outside.srt") + "\tkey",
            Path.Combine(_root, "outside.srt") + "\tkey",
        });

        var changed = new HashSet<string>();
        Assert.Equal(1, new SubtitleFiles(NullLogger.Instance).RemoveDownloaded(_root, changed));

        Assert.False(File.Exists(Path.Combine(season, "Lost S01E01.eng.srt")));
        Assert.True(File.Exists(Path.Combine(season, "Lost S01E01.fre.srt")));
        Assert.True(File.Exists(Path.Combine(_root, "outside.srt")));
        Assert.False(File.Exists(Path.Combine(_root, "Lost", SubtitleFiles.ManifestFileName)));
        Assert.Single(changed);
    }
}
