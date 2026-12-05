using System;
using System.Globalization;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// Where the segments of a session's playlist start, and where the source's frames fall among them.
/// </summary>
/// <remarks>
/// The server's playlist rounds a segment up to whole source frames and milliseconds, 1.002 seconds for one
/// second of 29.97 fps video, while its transcodes force a keyframe every whole second from their first
/// frame. A transcode that runs for minutes is a second off the playlist by then, and its segments no
/// longer meet those of one started later. Interpolated sessions mix segments of many transcodes, so all of
/// them put their keyframes where the playlist puts its segments.
/// </remarks>
/// <param name="SegmentTicks">The length of a segment in the playlist, in ticks.</param>
/// <param name="Source">The source's frame timing, or <c>null</c> when it is unknown.</param>
internal sealed record SegmentTiming(long SegmentTicks, SourceTiming? Source)
{
    /// <summary>
    /// Gets the length of a segment in seconds.
    /// </summary>
    public decimal Length => (decimal)SegmentTicks / TimeSpan.TicksPerSecond;

    /// <summary>
    /// Gets where the playlist starts a segment, which is where a transcode started there seeks to.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <returns>The position in seconds.</returns>
    public decimal StartOf(int segment) => segment * Length;

    /// <summary>
    /// Gets the seek position of a transcode started at a segment, written as the server writes it.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <returns>The position, as <c>hh:mm:ss.fff</c>.</returns>
    public string SeekTo(int segment)
        => TimeSpan.FromTicks(segment * SegmentTicks).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    /// <summary>
    /// Gets the source's timestamp at the position a transcode started at a segment seeks to.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <returns>The time in seconds, or <c>null</c> when the source's timing is unknown.</returns>
    public decimal? SourceTimeOf(int segment) => Source?.Start + StartOf(segment);

    /// <summary>
    /// Gets the time of the first frame of a transcode started at a segment.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <returns>The time in seconds, as the source's timestamps count it.</returns>
    public decimal FirstFrameOf(int segment) => KnownFirstFrameOf(segment) ?? StartOf(segment);

    /// <summary>
    /// Gets the time of the first frame of a transcode started at a segment, where the source's timing is known.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <returns>The time in seconds, as the source's timestamps count it, or <c>null</c>.</returns>
    public decimal? KnownFirstFrameOf(int segment) => Source?.FirstFrameAt(StartOf(segment));

    /// <summary>
    /// Gets the keyframe expression that makes a transcode started at a segment begin each later segment
    /// where the playlist does.
    /// </summary>
    /// <param name="segment">The segment the transcode starts at.</param>
    /// <returns>The value of <c>-force_key_frames</c>.</returns>
    public string KeyframesFrom(int segment)
    {
        // The expression counts from the first frame, which comes this long after the segment's start.
        var late = Source is null ? 0 : FirstFrameOf(segment) - Source.Start - StartOf(segment);
        return string.Create(CultureInfo.InvariantCulture, $"expr:gte(t,n_forced*{Length:0.######}-{late:0.######})");
    }
}
