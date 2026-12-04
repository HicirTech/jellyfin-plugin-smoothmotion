using System;
using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// Where the frames of a source's video fall in time, as ffprobe reports them.
/// </summary>
/// <param name="Start">The file's start time in seconds, which ffmpeg counts a seek from.</param>
/// <param name="VideoStart">The time of the first video frame in seconds.</param>
/// <param name="VideoRate">The video's frame rate, or <c>null</c> when it varies.</param>
internal sealed record SourceTiming(decimal Start, decimal VideoStart, FrameRate? VideoRate)
{
    // Rates further apart than this mean frames come at varying intervals.
    private const double VariableRateTolerance = 0.01;

    // Containers round timestamps; a frame this close to a position counts as being on it.
    private const decimal FrameTolerance = 0.0001m;

    /// <summary>
    /// Gets the time of the frame a transcode that seeks to a position starts with: the first one at or after it.
    /// </summary>
    /// <param name="position">The position, counted from the start of the file as <c>-ss</c> counts it.</param>
    /// <returns>The frame's time in seconds.</returns>
    public decimal FirstFrameAt(decimal position)
    {
        var target = Start + position;
        if (VideoRate is not { } rate || target <= VideoStart)
        {
            return Math.Max(target, VideoStart);
        }

        var frames = Math.Ceiling(((target - VideoStart) * rate.Numerator / rate.Denominator) - FrameTolerance);
        return VideoStart + (frames * rate.Denominator / rate.Numerator);
    }

    /// <summary>
    /// Reads ffprobe's JSON for the format's start time and one video stream.
    /// </summary>
    /// <param name="json">The output of <c>ffprobe -show_entries format=start_time:stream=start_time,r_frame_rate,avg_frame_rate -of json</c>.</param>
    /// <returns>The timing, or <c>null</c> when the output has no single stream.</returns>
    public static SourceTiming? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() != 1)
        {
            return null;
        }

        var stream = streams[0];
        var start = root.TryGetProperty("format", out var format) ? Seconds(format) ?? 0 : 0;
        var rate = Rate(stream, "r_frame_rate");
        var average = Rate(stream, "avg_frame_rate");
        var constant = rate is { } r && (average is not { } a || Math.Abs(ToDouble(r) - ToDouble(a)) <= ToDouble(r) * VariableRateTolerance);
        return new SourceTiming(start, Seconds(stream) ?? start, constant ? rate : null);
    }

    private static decimal? Seconds(JsonElement element)
        => element.TryGetProperty("start_time", out var value)
            && decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : null;

    private static FrameRate? Rate(JsonElement stream, string name)
    {
        if (!stream.TryGetProperty(name, out var value) || value.GetString()?.Split('/') is not [var top, var bottom]
            || !long.TryParse(top, NumberStyles.None, CultureInfo.InvariantCulture, out var numerator)
            || !long.TryParse(bottom, NumberStyles.None, CultureInfo.InvariantCulture, out var denominator)
            || numerator <= 0 || denominator <= 0)
        {
            return null;
        }

        return new FrameRate(numerator, denominator);
    }

    private static double ToDouble(FrameRate rate) => (double)rate.Numerator / rate.Denominator;
}
