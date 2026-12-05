using System;
using Jellyfin.Plugin.SmoothMotion.Transcoding;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public class StartFailuresTests
{
    private static readonly Guid Video = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static readonly DateTime Noon = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Find_KnowsNothingOfAVideoThatStarted()
    {
        Assert.False(new StartFailures().Find(Video, Noon, out var first));
        Assert.False(first);
    }

    [Fact]
    public void Find_TellsTheFirstRequestAfterAFailureFromLaterOnes()
    {
        var failures = new StartFailures();
        failures.Add(Video, Noon);

        Assert.True(failures.Find(Video, Noon.AddSeconds(1), out var first));
        Assert.True(first);
        Assert.True(failures.Find(Video, Noon.AddSeconds(2), out first));
        Assert.False(first);
    }

    [Fact]
    public void Find_HasAFirstRequestAgainAfterTheNextFailure()
    {
        var failures = new StartFailures();
        failures.Add(Video, Noon);
        failures.Find(Video, Noon.AddSeconds(1), out _);
        failures.Add(Video, Noon.AddMinutes(5));

        Assert.True(failures.Find(Video, Noon.AddMinutes(5).AddSeconds(1), out var first));
        Assert.True(first);
    }

    [Fact]
    public void Find_ForgetsAFailureAfterAnHour()
    {
        var failures = new StartFailures();
        failures.Add(Video, Noon);

        Assert.True(failures.Find(Video, Noon.AddMinutes(59), out _));
        Assert.False(failures.Find(Video, Noon.AddMinutes(61), out _));
    }
}
