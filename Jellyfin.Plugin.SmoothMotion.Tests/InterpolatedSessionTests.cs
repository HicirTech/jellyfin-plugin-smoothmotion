using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SmoothMotion.Transcoding;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public sealed class InterpolatedSessionTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "smoothmotion-tests-" + Guid.NewGuid().ToString("N"));
    private readonly InterpolatedSession _session;

    public InterpolatedSessionTests()
    {
        var plan = new InterpolationPlan("/media/a.mp4", null, 0, 1920, 1080, new FrameRate(30000, 1001));
        var setup = new SessionSetup(plan, string.Empty, new SegmentTiming(10_020_000, null), 302, 302.6m, ".mp4", null);
        _session = new InterpolatedSession("session", "device", Guid.Empty, Path.Combine(_folder, "abc.m3u8"), setup);
        Directory.CreateDirectory(_session.PassFolder);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task WaitForSegmentAsync_EndsAtOnceWhenThePlayerStartsToSeek()
    {
        _session.BeginRun(10, DateTime.UtcNow);
        var watch = Stopwatch.StartNew();
        var wait = _session.WaitForSegmentAsync(12, TimeSpan.FromSeconds(5), CancellationToken.None);

        _session.Release();

        Assert.False(await wait);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task WaitForSegmentAsync_EndsWhenTheSegmentIsThere()
    {
        _session.BeginRun(10, DateTime.UtcNow);
        var wait = _session.WaitForSegmentAsync(12, TimeSpan.FromSeconds(5), CancellationToken.None);

        await File.WriteAllBytesAsync(_session.SegmentPath(12), [1]);

        Assert.True(await wait);
    }

    [Fact]
    public async Task WaitForSegmentAsync_DoesNotWaitForWhatNoRunMakes()
    {
        Assert.False(await _session.WaitForSegmentAsync(12, TimeSpan.FromSeconds(5), CancellationToken.None));

        _session.BeginRun(20, DateTime.UtcNow);

        Assert.False(await _session.WaitForSegmentAsync(12, TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task FindOriginal_TakesTheServersSegmentOrAPasss()
    {
        Assert.Null(_session.FindOriginal(7));

        await File.WriteAllBytesAsync(_session.PassPath(7), [1]);
        await File.WriteAllBytesAsync(Path.Combine(_folder, "abc8.mp4"), [1]);

        Assert.Equal(_session.PassPath(7), _session.FindOriginal(7));
        Assert.EndsWith("abc8.mp4", _session.FindOriginal(8), StringComparison.Ordinal);
        Assert.Equal(9, _session.FirstMissingOriginal(7, 20));
        Assert.Null(_session.FirstMissingOriginal(7, 9));
        Assert.Equal(2, _session.MissingOriginalsFrom(5, 20));
    }

    [Fact]
    public void IsUnavailable_RemembersTheSegmentsNothingCouldMakeForAMinute()
    {
        var now = DateTime.UtcNow;
        Assert.False(_session.IsUnavailable(35, now));

        _session.NoteUnavailable(35, now);
        _session.NoteUnavailable(38, now.AddSeconds(40));

        Assert.True(_session.IsUnavailable(35, now.AddSeconds(59)));
        Assert.True(_session.IsUnavailable(38, now.AddSeconds(59)));
        Assert.False(_session.IsUnavailable(36, now.AddSeconds(59)));
        Assert.False(_session.IsUnavailable(35, now.AddSeconds(60)));

        // A note that has run out goes when the next one comes.
        _session.NoteUnavailable(40, now.AddSeconds(70));

        Assert.False(_session.IsUnavailable(35, now.AddSeconds(70)));
        Assert.True(_session.IsUnavailable(38, now.AddSeconds(70)));
        Assert.True(_session.IsUnavailable(40, now.AddSeconds(70)));
    }

    [Fact]
    public void ServerSeeksBefore_IsForSegmentsInTheLastFiveSeconds()
    {
        // The video is 302.6 s long, and segment 297 starts at 297.594 s.
        Assert.False(_session.Setup.ServerSeeksBefore(0));
        Assert.False(_session.Setup.ServerSeeksBefore(297));
        Assert.True(_session.Setup.ServerSeeksBefore(298));
        Assert.False((_session.Setup with { Runtime = null }).ServerSeeksBefore(298));
    }

    [Fact]
    public async Task ServerNext_FollowsTheServersFinishedSegments()
    {
        _session.ServerStartsAt(5);
        Assert.Equal(5, _session.ServerNext);

        await File.WriteAllBytesAsync(Path.Combine(_folder, "abc5.mp4"), [1]);
        await File.WriteAllBytesAsync(Path.Combine(_folder, "abc6.mp4"), [1]);

        Assert.Equal(7, _session.ServerNext);
    }
}
