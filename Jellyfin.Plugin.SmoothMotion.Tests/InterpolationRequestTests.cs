using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public class InterpolationRequestTests
{
    [Theory]
    [InlineData(20006060, true)]
    [InlineData(10006060, true)]
    [InlineData(20000000, false)]
    [InlineData(20000001, false)]
    [InlineData(6060, true)]
    [InlineData(0, false)]
    public void IsMarked_LooksAtTheLastFourDigits(long bitrate, bool expected)
    {
        Assert.Equal(expected, InterpolationRequest.IsMarked(bitrate));
    }

    [Theory]
    [InlineData(60f, true)]
    [InlineData(59.94f, true)]
    [InlineData(30f, false)]
    [InlineData(null, false)]
    public void IsRequested_TakesSixtyAndNtscSixty(float? framerate, bool expected)
    {
        Assert.Equal(expected, InterpolationRequest.IsRequested(framerate));
    }

    [Fact]
    public void CanInterpolate_TakesProgressiveEightBitVideoBelowSixty()
    {
        Assert.True(InterpolationRequest.CanInterpolate(Video(29.97f)));
        Assert.True(InterpolationRequest.CanInterpolate(Video(23.976f)));
    }

    [Fact]
    public void CanInterpolate_RefusesSixtyInterlacedDeepAndUnknownRate()
    {
        Assert.False(InterpolationRequest.CanInterpolate(Video(59.94f)));
        Assert.False(InterpolationRequest.CanInterpolate(Video(120f)));
        Assert.False(InterpolationRequest.CanInterpolate(Video(29.97f, interlaced: true)));
        Assert.False(InterpolationRequest.CanInterpolate(Video(29.97f, bitDepth: 10)));
        Assert.False(InterpolationRequest.CanInterpolate(Video(null)));
    }

    [Fact]
    public void CanInterpolate_LeavesVideoThatIsStoredTurnedAlone()
    {
        var video = Video(29.97f);
        video.Rotation = 90;

        Assert.False(InterpolationRequest.CanInterpolate(video));

        video.Rotation = 0;

        Assert.True(InterpolationRequest.CanInterpolate(video));
    }

    [Fact]
    public void CanInterpolate_UsesTheRealRateWhenTheAverageIsMissing()
    {
        var video = Video(null);
        video.RealFrameRate = 25f;

        Assert.True(InterpolationRequest.CanInterpolate(video));
    }

    private static MediaStream Video(float? rate, bool interlaced = false, int bitDepth = 8) => new()
    {
        Type = MediaStreamType.Video,
        AverageFrameRate = rate,
        IsInterlaced = interlaced,
        BitDepth = bitDepth
    };
}
