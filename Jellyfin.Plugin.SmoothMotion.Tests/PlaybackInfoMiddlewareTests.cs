using System;
using System.Linq;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.SmoothMotion.Playback;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public class PlaybackInfoMiddlewareTests
{
    // What the web client posts, cut down to its ways of taking a transcode: audio, video as HLS in fMP4
    // and in MPEG-TS segments, and video as one file.
    private const string WebClientRequest = """
        {"DeviceProfile":{"MaxStreamingBitrate":120000000,"TranscodingProfiles":[
            {"Container":"mp4","Type":"Audio","AudioCodec":"aac","Context":"Streaming","Protocol":"hls"},
            {"Container":"mp4","Type":"Video","AudioCodec":"aac,opus,flac","VideoCodec":"hevc,h264","Context":"Streaming","Protocol":"hls"},
            {"Container":"ts","Type":"Video","AudioCodec":"aac,mp3","VideoCodec":"h264","Context":"Streaming","Protocol":"hls"},
            {"Container":"mp4","Type":"Video","AudioCodec":"aac","VideoCodec":"h264","Context":"Static","Protocol":"http"}]}}
        """;

    private const string TransportStreamUrl =
        "/videos/abc/master.m3u8?DeviceId=d&MediaSourceId=abc&VideoCodec=h264&AudioCodec=aac,mp3&PlaySessionId=p&SegmentContainer=ts&MinSegments=1";

    [Fact]
    public void KeepTransportStreamSegments_LeavesHlsVideoOnlyItsTransportStreamProfile()
    {
        var posted = JsonNode.Parse(WebClientRequest)!.AsObject();

        Assert.True(PlaybackInfoMiddleware.KeepTransportStreamSegments(posted));
        Assert.Equal(
            ["mp4 Audio hls", "ts Video hls", "mp4 Video http"],
            posted["DeviceProfile"]!["TranscodingProfiles"]!.AsArray().Select(profile => $"{profile!["Container"]} {profile["Type"]} {profile["Protocol"]}"));
    }

    [Fact]
    public void KeepTransportStreamSegments_LeavesAProfileWithoutOneAsItWas()
    {
        var posted = JsonNode.Parse(WebClientRequest.Replace("\"Container\":\"ts\"", "\"Container\":\"mkv\"", StringComparison.Ordinal))!.AsObject();

        Assert.False(PlaybackInfoMiddleware.KeepTransportStreamSegments(posted));
        Assert.Equal(4, posted["DeviceProfile"]!["TranscodingProfiles"]!.AsArray().Count);
    }

    [Fact]
    public void KeepTransportStreamSegments_FindsNoneInARequestWithoutAProfile()
    {
        Assert.False(PlaybackInfoMiddleware.KeepTransportStreamSegments(JsonNode.Parse("""{"MaxStreamingBitrate":20006060}""")!.AsObject()));
    }

    [Fact]
    public void AskForSmoothVideo_AsksForSixtyFramesInOneSecondSegments()
    {
        Assert.Equal(TransportStreamUrl + "&Framerate=60&SegmentLength=1", PlaybackInfoMiddleware.AskForSmoothVideo(TransportStreamUrl, false));
    }

    [Fact]
    public void AskForSmoothVideo_ScalesALargerSourceDown()
    {
        Assert.Equal(TransportStreamUrl + "&Framerate=60&MaxWidth=1920&MaxHeight=1080&SegmentLength=1", PlaybackInfoMiddleware.AskForSmoothVideo(TransportStreamUrl, true));
    }

    [Theory]
    [InlineData("/videos/abc/master.m3u8?DeviceId=d&VideoCodec=hevc,h264&SegmentContainer=mp4&MinSegments=1")]
    [InlineData("/videos/abc/stream.mp4?DeviceId=d&VideoCodec=h264&AudioCodec=aac")]
    public void AskForSmoothVideo_LeavesWhatIsNotHlsInTransportStreamSegmentsAlone(string url)
    {
        Assert.Equal(url, PlaybackInfoMiddleware.AskForSmoothVideo(url, true));
    }
}
