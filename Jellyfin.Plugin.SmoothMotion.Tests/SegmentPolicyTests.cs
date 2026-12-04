using System;
using Jellyfin.Plugin.SmoothMotion.Playback;
using Jellyfin.Plugin.SmoothMotion.Transcoding;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public class SegmentPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(2.3, "1.002", 4)]
    [InlineData(2.6, "1.002", 5)]
    [InlineData(0.2, "1.002", 2)]
    [InlineData(20, "1", 8)]
    [InlineData(2.5, "3.004", 2)]
    public void Lead_CoversARunsStartAndThePlayersMargin(double firstSegmentSeconds, string segmentLength, int expected)
    {
        var length = decimal.Parse(segmentLength, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(expected, SegmentPolicy.Lead(TimeSpan.FromSeconds(firstSegmentSeconds), length));
    }

    [Fact]
    public void RunStart_SkipsWhatIsAlreadyInterpolated()
    {
        Assert.Equal(104, SegmentPolicy.RunStart(100, 100, 4));
        Assert.Equal(150, SegmentPolicy.RunStart(100, 150, 4));
    }

    [Theory]
    [InlineData(104, 104, false, 104, true)]
    [InlineData(100, 108, false, 110, true)]
    [InlineData(110, 110, false, 104, false)]
    [InlineData(50, 60, false, 104, false)]
    [InlineData(100, 104, true, 104, false)]
    public void Covers_OnlyARunThatGetsThereAsSoonAsANewOne(int runStart, int runNext, bool ended, int start, bool expected)
    {
        var run = new RunState(runStart, Now, runNext, null, null, ended);

        Assert.Equal(expected, SegmentPolicy.Covers(run, start, 4));
    }

    [Fact]
    public void Covers_NothingWithoutARun()
    {
        Assert.False(SegmentPolicy.Covers(null, 104, 4));
    }

    [Theory]
    [InlineData(100, 90, 100, true, true)]
    [InlineData(103, 90, 100, true, true)]
    [InlineData(104, 90, 100, true, false)]
    [InlineData(99, 90, 100, true, false)]
    [InlineData(80, 90, 100, true, false)]
    [InlineData(101, 90, 100, false, false)]
    public void ComesSoon_OnlyWhatARunningTranscodeMakesNext(int segment, int start, int next, bool running, bool expected)
    {
        Assert.Equal(expected, SegmentPolicy.ComesSoon(segment, start, next, running));
    }

    [Fact]
    public void IsLeftBehind_OnceThePlayerIsHalfAMinuteAhead()
    {
        var run = new RunState(0, Now, 10, null, null, false);

        Assert.False(SegmentPolicy.IsLeftBehind(run, 40));
        Assert.True(SegmentPolicy.IsLeftBehind(run, 41));
    }

    [Fact]
    public void AfterSeek_TakesThePlayerToBeHalfwayThroughItsSegment()
    {
        Assert.Equal(new PlaybackPoint(Now, 100.701m, false), SegmentPolicy.AfterSeek(100.2m, 1.002m, Now));
    }

    [Theory]
    [InlineData("101.5", 1, true)]
    [InlineData("99.8", 1, true)]
    [InlineData("99.6", 1, false)]
    [InlineData("103.8", 1, false)]
    [InlineData("103.8", 3, true)]
    [InlineData("40", 1, false)]
    public void FitsSeek_OnlyAPositionThePlayerCanHaveReachedSinceItsSeek(string position, double secondsSince, bool expected)
    {
        var seeked = SegmentPolicy.AfterSeek(100.2m, 1.002m, Now);

        Assert.Equal(expected, SegmentPolicy.FitsSeek(decimal.Parse(position, System.Globalization.CultureInfo.InvariantCulture), seeked, 1.002m, Now.AddSeconds(secondsSince)));
    }

    [Fact]
    public void DueAt_CountsOnFromWhereThePlayerWasSeen()
    {
        Assert.Equal(Now.AddSeconds(8), SegmentPolicy.DueAt(110, new PlaybackPoint(Now.AddSeconds(-2), 100, false)));
        Assert.Equal(DateTime.MaxValue, SegmentPolicy.DueAt(110, new PlaybackPoint(Now, 100, true)));
    }

    [Theory]
    [InlineData(5, 2.0, 3)]
    [InlineData(5, 3.5, 4)]
    [InlineData(5, 4.5, 0)]
    [InlineData(0.5, 0.1, 0)]
    [InlineData(60, 2.0, 3)]
    [InlineData(60, 3.5, 4)]
    [InlineData(5, -5.0, 0)]
    public void Hold_WaitsOnlyWhileThePlayerHasVideoLeft(double dueInSeconds, double readyInSeconds, double expectedSeconds)
    {
        var hold = SegmentPolicy.Hold(Now, Now.AddSeconds(dueInSeconds), Now.AddSeconds(readyInSeconds));

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), hold);
    }

    [Fact]
    public void Hold_NeverWaitsForASegmentNoRunMakes()
    {
        Assert.Equal(TimeSpan.Zero, SegmentPolicy.Hold(Now, Now.AddSeconds(30), null));
    }

    [Fact]
    public void Hold_WaitsForAPausedPlayerAsLongAsARequestMay()
    {
        Assert.Equal(SegmentPolicy.MaxHold, SegmentPolicy.Hold(Now, DateTime.MaxValue, Now.AddSeconds(3.5)));
    }

    [Fact]
    public void EstimateReadyAt_CountsFromTheStartBeforeTheFirstSegment()
    {
        var run = new RunState(10, Now, 10, null, null, false);

        Assert.Equal(Now.AddSeconds(2.5 + 2), run.EstimateReadyAt(12, 1, TimeSpan.FromSeconds(2.5)));
    }

    [Fact]
    public void EstimateReadyAt_FollowsTheRunsOwnSpeedOnceItShows()
    {
        // Segments 10 to 13 are finished, the last three within six seconds.
        var run = new RunState(10, Now, 14, Now.AddSeconds(2), Now.AddSeconds(8), false);

        Assert.Equal(Now.AddSeconds(8 + 6), run.EstimateReadyAt(16, 1, TimeSpan.FromSeconds(2.5)));
        Assert.Equal(Now.AddSeconds(8), run.EstimateReadyAt(12, 1, TimeSpan.FromSeconds(2.5)));
    }

    [Fact]
    public void EstimateReadyAt_IsNothingForSegmentsTheRunDoesNotMake()
    {
        Assert.Null(new RunState(10, Now, 14, Now, Now, false).EstimateReadyAt(9, 1, TimeSpan.Zero));
        Assert.Null(new RunState(10, Now, 14, Now, Now, true).EstimateReadyAt(14, 1, TimeSpan.Zero));
    }
}
