using Jellyfin.Plugin.Jellyshare.Remote;
using Xunit;

namespace Jellyshare.Tests;

public class RelayContentTypesTests
{
    [Theory]
    [InlineData("video/x-matroska", "video/x-matroska")]
    [InlineData("video/mp4", "video/mp4")]
    [InlineData("audio/flac", "audio/flac")]
    [InlineData("text/html", "application/octet-stream")]
    [InlineData("image/svg+xml", "application/octet-stream")]
    [InlineData("application/javascript", "application/octet-stream")]
    [InlineData(null, "application/octet-stream")]
    public void Only_video_and_audio_pass_through(string? upstream, string served)
    {
        Assert.Equal(served, RelayContentTypes.Safe(upstream));
    }
}
