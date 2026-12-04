using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// What ffprobe tells about a source's video that the server's own metadata lacks.
/// </summary>
/// <param name="Timing">Where its frames fall in time.</param>
/// <param name="Width">The width of its frames.</param>
/// <param name="Height">The height of its frames.</param>
/// <param name="PixelAspect">The shape of its pixels as <c>width:height</c>, or <c>null</c> when it names none.</param>
internal sealed record SourceVideo(SourceTiming Timing, int Width, int Height, string? PixelAspect)
{
    /// <summary>
    /// Reads ffprobe's JSON for the format's start time and one video stream.
    /// </summary>
    /// <param name="json">The output of ffprobe with <c>-of json</c> for one stream.</param>
    /// <returns>The video, or <c>null</c> when the output has no single stream.</returns>
    public static SourceVideo? Parse(string json)
    {
        if (SourceTiming.Parse(json) is not { } timing)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        var stream = document.RootElement.GetProperty("streams")[0];
        var aspect = stream.TryGetProperty("sample_aspect_ratio", out var named) ? named.GetString() : null;
        return new SourceVideo(
            timing,
            stream.TryGetProperty("width", out var width) ? width.GetInt32() : 0,
            stream.TryGetProperty("height", out var height) ? height.GetInt32() : 0,
            Parts(aspect) is null ? null : aspect);
    }

    /// <summary>
    /// Gets the pixel shape the server's scaling leaves on frames of a given size, which its encoder writes
    /// into the stream; frames that come from the worker have lost it.
    /// </summary>
    /// <param name="width">The output width.</param>
    /// <param name="height">The output height.</param>
    /// <returns>The shape as ffmpeg's <c>setsar</c> takes it, or <c>null</c> when the source names none.</returns>
    public string? PixelAspectAt(int width, int height)
    {
        if (Parts(PixelAspect) is not var (numerator, denominator) || Width <= 0 || Height <= 0)
        {
            return null;
        }

        // Scaling keeps the picture's shape: pixels get wider by as much as the frame gets narrower.
        var top = numerator * Width * height;
        var bottom = denominator * width * Height;
        var divisor = BigInteger.GreatestCommonDivisor(top, bottom);
        return string.Create(CultureInfo.InvariantCulture, $"{top / divisor}/{bottom / divisor}");
    }

    private static (BigInteger Numerator, BigInteger Denominator)? Parts(string? aspect)
        => aspect?.Split(':') is [var top, var bottom]
            && long.TryParse(top, NumberStyles.None, CultureInfo.InvariantCulture, out var numerator)
            && long.TryParse(bottom, NumberStyles.None, CultureInfo.InvariantCulture, out var denominator)
            && numerator > 0 && denominator > 0
            ? (numerator, denominator)
            : null;
}
