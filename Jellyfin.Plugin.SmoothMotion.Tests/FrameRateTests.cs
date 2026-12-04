using Jellyfin.Plugin.SmoothMotion.Transcoding;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public class FrameRateTests
{
    [Theory]
    [InlineData(29.97003f, 30000, 1001)]
    [InlineData(23.976025f, 24000, 1001)]
    [InlineData(30f, 30, 1)]
    [InlineData(24f, 24, 1)]
    [InlineData(25f, 25, 1)]
    [InlineData(12.5f, 25, 2)]
    public void FromRate_GivesTheExactFraction(float rate, long numerator, long denominator)
    {
        var fraction = FrameRate.FromRate(rate);

        Assert.Equal(new FrameRate(numerator, denominator), fraction);
    }

    [Theory]
    [InlineData(30000, 1001, "60000/1001")]
    [InlineData(24000, 1001, "60000/1001")]
    [InlineData(30, 1, "60/1")]
    [InlineData(25, 1, "60/1")]
    public void Smooth_KeepsNtscTimingAndOtherwiseUsesSixty(long numerator, long denominator, string expected)
    {
        var smooth = new FrameRate(numerator, denominator).Smooth;

        Assert.Equal(expected, smooth.ToString());
    }
}
