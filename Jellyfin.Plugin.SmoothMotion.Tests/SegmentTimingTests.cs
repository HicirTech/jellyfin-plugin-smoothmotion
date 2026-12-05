using Jellyfin.Plugin.SmoothMotion.Transcoding;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public class SegmentTimingTests
{
    // What ffprobe says about the dev sample: the video's first frame comes two frames after the file's start.
    private const string Probed =
        """{"programs":[],"streams":[{"r_frame_rate":"30000/1001","avg_frame_rate":"30000/1001","start_time":"0.066733"}],"format":{"start_time":"0.000000"}}""";

    // The server's playlist has 1.002 second segments for one second of 29.97 fps video.
    private static readonly SegmentTiming Timing = new(10_020_000, SourceTiming.Parse(Probed));

    [Fact]
    public void Parse_ReadsTheStartTimesAndTheRate()
    {
        Assert.Equal(new SourceTiming(0, 0.066733m, new FrameRate(30000, 1001)), SourceTiming.Parse(Probed));
    }

    [Fact]
    public void SourceTimeOf_CountsASegmentsStartFromTheFilesStartTime()
    {
        // A recording whose timestamps start an hour in.
        var recording = new SegmentTiming(10_020_000, new SourceTiming(3601.4m, 3601.465m, new FrameRate(30000, 1001)));

        Assert.Equal(3611.42m, recording.SourceTimeOf(10));
        Assert.Null(new SegmentTiming(10_020_000, null).SourceTimeOf(10));
    }

    [Fact]
    public void Parse_HasNoRateForFramesAtVaryingIntervals()
    {
        var timing = SourceTiming.Parse("""{"streams":[{"r_frame_rate":"120/1","avg_frame_rate":"2997/100","start_time":"0.5"}],"format":{"start_time":"0.5"}}""");

        Assert.Equal(new SourceTiming(0.5m, 0.5m, null), timing);
    }

    [Theory]
    [InlineData("1:1", 1920, 1080, 1920, 1080, "1/1")]
    [InlineData("1:1", 3840, 2160, 1920, 1080, "1/1")]
    [InlineData("32:27", 720, 480, 854, 480, "1280/1281")]
    [InlineData("0:1", 1920, 1080, 1920, 1080, null)]
    [InlineData("N/A", 1920, 1080, 1920, 1080, null)]
    public void PixelAspectAt_IsWhatScalingLeavesOfTheSourcesPixelShape(string named, int width, int height, int outputWidth, int outputHeight, string? expected)
    {
        var json = Probed.Replace("\"r_frame_rate\"", $"\"sample_aspect_ratio\":\"{named}\",\"width\":{width},\"height\":{height},\"r_frame_rate\"", System.StringComparison.Ordinal);

        Assert.Equal(expected, SourceVideo.Parse(json)!.PixelAspectAt(outputWidth, outputHeight));
    }

    [Fact]
    public void Parse_WantsExactlyOneStream()
    {
        Assert.Null(SourceTiming.Parse("""{"streams":[],"format":{"start_time":"0.000000"}}"""));
    }

    [Theory]
    [InlineData("0", "0.066733")]
    [InlineData("249.498", "249.515933")]
    [InlineData("0.066733", "0.066733")]
    public void FirstFrameAt_IsTheFirstFrameAtOrAfterThePosition(string position, string expected)
    {
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Timing.Source!.FirstFrameAt(decimal.Parse(position, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void FirstFrameAt_CountsASeekFromTheFilesStart()
    {
        // A recording that starts at 1.4 seconds: seeking ten seconds in lands on 11.4.
        var recording = new SourceTiming(1.4m, 1.4m, new FrameRate(25, 1));

        Assert.Equal(11.4m, recording.FirstFrameAt(10));
        Assert.Equal(11.44m, recording.FirstFrameAt(10.01m));
    }

    [Fact]
    public void FirstFrameAt_IsThePositionItselfWhenTheRateVaries()
    {
        Assert.Equal(10.5m, new SourceTiming(0.5m, 0.5m, null).FirstFrameAt(10));
    }

    [Fact]
    public void SeekTo_WritesTheSegmentsStartAsTheServerDoes()
    {
        Assert.Equal("00:04:09.498", Timing.SeekTo(249));
        Assert.Equal(249.498m, Timing.StartOf(249));
        Assert.Equal(249.515933m, Timing.FirstFrameOf(249));
    }

    [Fact]
    public void KeyframesFrom_PutsThemWhereThePlaylistStartsItsSegments()
    {
        // Counted from the transcode's first frame, which comes a little after its segment starts.
        Assert.Equal("expr:gte(t,n_forced*1.002-0.066733)", Timing.KeyframesFrom(0));
        Assert.Equal("expr:gte(t,n_forced*1.002-0.017933)", Timing.KeyframesFrom(249));
    }

    [Fact]
    public void KeyframesFrom_CountsFromTheSegmentsStartWhenTheSourceIsUnknown()
    {
        var timing = new SegmentTiming(10_020_000, null);

        Assert.Equal("expr:gte(t,n_forced*1.002-0)", timing.KeyframesFrom(5));
        Assert.Equal(5.01m, timing.FirstFrameOf(5));
    }
}
