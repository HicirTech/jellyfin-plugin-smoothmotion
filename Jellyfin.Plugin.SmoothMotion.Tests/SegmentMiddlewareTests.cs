using Jellyfin.Plugin.SmoothMotion.Playback;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public class SegmentMiddlewareTests
{
    [Theory]
    [InlineData("bytes=0-", 0, 1000)]
    [InlineData("bytes=100-", 100, 900)]
    [InlineData("bytes=100-199", 100, 100)]
    [InlineData("bytes=900-5000", 900, 100)]
    [InlineData("bytes=-200", 800, 200)]
    public void TryReadRange_FindsThePartAskedFor(string header, long start, long length)
    {
        Assert.True(SegmentMiddleware.TryReadRange(header, 1000, out var from, out var count));
        Assert.Equal((start, length), (from, count));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bytes=1000-")]
    [InlineData("bytes=5-2")]
    [InlineData("bytes=0-10,20-30")]
    [InlineData("items=0-10")]
    public void TryReadRange_AnswersAnythingElseWithTheWholeFile(string? header)
    {
        Assert.False(SegmentMiddleware.TryReadRange(header, 1000, out var from, out var count));
        Assert.Equal((0, 1000), (from, count));
    }

    [Fact]
    public void SegmentTicksOf_ReadsTheFirstSegmentsLengthNotTheInitSegments()
    {
        const string Playlist = """
            #EXTM3U
            #EXT-X-MAP:URI="hls1/main/-1.mp4?Framerate=60&SegmentLength=1&runtimeTicks=0&actualSegmentLengthTicks=0"
            #EXTINF:1.002000, nodesc
            hls1/main/0.mp4?Framerate=60&SegmentLength=1&runtimeTicks=0&actualSegmentLengthTicks=10020000
            """;

        Assert.Equal(10_020_000, SegmentMiddleware.SegmentTicksOf(Playlist));
    }

    [Fact]
    public void SegmentTicksOf_IsNothingForAPlaylistWithoutSegments()
    {
        Assert.Null(SegmentMiddleware.SegmentTicksOf("#EXTM3U\n#EXT-X-ENDLIST\n"));
    }
}
