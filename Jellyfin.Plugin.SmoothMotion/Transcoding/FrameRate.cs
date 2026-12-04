using System;
using System.Globalization;
using System.Numerics;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// A frame rate as an exact fraction, the form ffmpeg and VapourSynth take it in.
/// </summary>
/// <param name="Numerator">Frames.</param>
/// <param name="Denominator">Seconds.</param>
internal readonly record struct FrameRate(long Numerator, long Denominator)
{
    // 23.976, 29.97 and 59.94 fps are 24000/1001, 30000/1001 and 60000/1001, which a float only approximates.
    private const long NtscDenominator = 1001;
    private const double NtscTolerance = 0.005;
    private const long Millis = 1000;

    /// <summary>
    /// Gets the rate interpolated video plays at: 60000/1001 for NTSC rates, 60 otherwise.
    /// </summary>
    public FrameRate Smooth => Denominator == NtscDenominator
        ? new FrameRate(InterpolationRequest.TargetFrameRate * Millis, NtscDenominator)
        : new FrameRate(InterpolationRequest.TargetFrameRate, 1);

    /// <summary>
    /// Turns a frame rate reported as a number into a fraction.
    /// </summary>
    /// <param name="rate">The frame rate.</param>
    /// <returns>The fraction.</returns>
    public static FrameRate FromRate(float rate)
    {
        var ntscFrames = Math.Round(rate * NtscDenominator / Millis) * Millis;
        if (Math.Abs((ntscFrames / NtscDenominator) - rate) < NtscTolerance)
        {
            return new FrameRate((long)ntscFrames, NtscDenominator);
        }

        var numerator = (long)Math.Round(rate * Millis);
        var divisor = (long)BigInteger.GreatestCommonDivisor(numerator, Millis);
        return new FrameRate(numerator / divisor, Millis / divisor);
    }

    /// <inheritdoc />
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Numerator}/{Denominator}");
}
