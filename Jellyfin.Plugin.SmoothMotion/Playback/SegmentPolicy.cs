using System;
using Jellyfin.Plugin.SmoothMotion.Transcoding;

namespace Jellyfin.Plugin.SmoothMotion.Playback;

/// <summary>
/// Decides, segment by segment, whether a player gets the interpolated segment or the server's own.
/// </summary>
/// <remarks>
/// The server's transcode runs many times faster than playback and has a segment within milliseconds of a
/// seek; interpolation runs about one and a half times faster and needs seconds to start. A request waits
/// for the interpolated segment only as long as the player can play on without it.
/// </remarks>
internal static class SegmentPolicy
{
    /// <summary>
    /// How fast runs make video while they have not shown it, in seconds of video per second.
    /// </summary>
    public const double ExpectedSpeed = 1.2;

    /// <summary>
    /// How many segments a pass makes where the server's transcode has not been: more than a player
    /// loads ahead, and done in under two seconds, after which the encoder is free again.
    /// </summary>
    public const int PassSegments = 20;

    /// <summary>
    /// How far past the segment a player just got the source as it is has to be there: what a player loads ahead.
    /// </summary>
    public const int Ahead = 12;

    // A run started this many segments after a seek target has its first segment ready by the time the
    // player gets there; fewer would waste them, more would show the original longer.
    private const int MinLead = 2;
    private const int MaxLead = 8;

    // A player this far ahead of a run will not see its segments before the run would start over.
    private const int FarAhead = 30;

    // A seek lands anywhere in its segment, so the player has between all and none of it left to play;
    // it is taken to have half.
    private const decimal SeekOffset = 0.5m;

    // A transcode of the source as it is makes about this many segments in the time another takes to start.
    private const int Reach = 4;

    /// <summary>
    /// The time a player needs between getting a segment and playing it.
    /// </summary>
    public static readonly TimeSpan Margin = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest a request is held. A run has its first segment within this time; a browser's own
    /// player cannot seek while a request of its is held, unless the web client script tells of the seek.
    /// </summary>
    public static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(4);

    // An estimate this far in the past is no estimate any more.
    private static readonly TimeSpan Overdue = TimeSpan.FromSeconds(3);

    // How long past its expected time a segment is still waited for: about the time a run takes for one.
    private static readonly TimeSpan Late = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets how many segments after a seek target a run starts.
    /// </summary>
    /// <param name="firstSegment">How long runs take to finish their first segment.</param>
    /// <param name="segmentLength">The length of a segment in seconds.</param>
    /// <returns>The number of segments the server's transcode provides first.</returns>
    public static int Lead(TimeSpan firstSegment, decimal segmentLength)
        => Math.Clamp((int)Math.Ceiling(((decimal)(firstSegment + Margin).TotalSeconds / segmentLength) + SeekOffset), MinLead, MaxLead);

    /// <summary>
    /// Gets where a run for a seek target starts: no sooner than the lead after it, and not before the
    /// interpolated segments that already follow it run out.
    /// </summary>
    /// <param name="target">The segment the player seeked to.</param>
    /// <param name="firstMissing">The first segment from the target on that is not interpolated yet.</param>
    /// <param name="lead">The lead.</param>
    /// <returns>The segment.</returns>
    public static int RunStart(int target, int firstMissing, int lead) => Math.Max(firstMissing, target + lead);

    /// <summary>
    /// Gets whether a run makes the segments from a start about as soon as a new run would.
    /// </summary>
    /// <param name="run">The run, if there is one.</param>
    /// <param name="start">The first segment wanted.</param>
    /// <param name="lead">The lead, about as many segments as a run makes while a new one starts.</param>
    /// <returns><c>true</c> when the run should go on.</returns>
    public static bool Covers(RunState? run, int start, int lead)
        => run is { Ended: false } current && current.Start <= start && current.Next + lead >= start;

    /// <summary>
    /// Gets whether a transcode of the source as it is reaches a segment soon enough to wait for it
    /// instead of starting another.
    /// </summary>
    /// <param name="segment">The segment wanted.</param>
    /// <param name="start">The segment the transcode started at.</param>
    /// <param name="next">The first segment it has not finished.</param>
    /// <param name="running">Whether it is running.</param>
    /// <returns><c>true</c> when the segment is among the next few it makes.</returns>
    public static bool ComesSoon(int segment, int start, int next, bool running)
        => running && segment >= start && segment >= next && segment - next < Reach;

    /// <summary>
    /// Gets whether a player has got so far ahead of a run that the run is of no use to it.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="segment">The segment the player asks for.</param>
    /// <returns><c>true</c> when the run should start over.</returns>
    public static bool IsLeftBehind(RunState run, int segment) => !run.Ended && segment > run.Next + FarAhead;

    /// <summary>
    /// Gets where a player is taken to be once the segment it seeked to has gone out.
    /// </summary>
    /// <param name="segmentStart">Where the segment starts, in seconds.</param>
    /// <param name="segmentLength">The length of a segment in seconds.</param>
    /// <param name="servedAt">When the segment went out.</param>
    /// <returns>The point playback goes on from.</returns>
    public static PlaybackPoint AfterSeek(decimal segmentStart, decimal segmentLength, DateTime servedAt)
        => new(servedAt, segmentStart + (segmentLength * SeekOffset), false);

    /// <summary>
    /// Gets whether a position the server has for a player fits the player's last seek. A report that was
    /// on its way when the player seeked still tells where it was before.
    /// </summary>
    /// <param name="position">The position the server has, in seconds.</param>
    /// <param name="seeked">Where the seek put the player.</param>
    /// <param name="segmentLength">The length of a segment in seconds.</param>
    /// <param name="now">The time.</param>
    /// <returns><c>true</c> when the player can be there.</returns>
    public static bool FitsSeek(decimal position, PlaybackPoint seeked, decimal segmentLength, DateTime now)
        => position >= seeked.Position - segmentLength
            && position <= seeked.Position + segmentLength + (decimal)Math.Max(0, (now - seeked.At).TotalSeconds);

    /// <summary>
    /// Gets when a player reaches a position, from where it was last seen playing.
    /// </summary>
    /// <param name="position">The position in seconds.</param>
    /// <param name="seen">Where the player was seen.</param>
    /// <returns>The time, or <see cref="DateTime.MaxValue"/> while it is paused.</returns>
    public static DateTime DueAt(decimal position, PlaybackPoint seen)
        => seen.Paused ? DateTime.MaxValue : seen.At + TimeSpan.FromSeconds((double)(position - seen.Position));

    /// <summary>
    /// Gets how long to hold a request for its interpolated segment.
    /// </summary>
    /// <param name="now">The time.</param>
    /// <param name="due">When the player reaches the segment.</param>
    /// <param name="readyAt">When the interpolated segment is expected, or <c>null</c> when it is not.</param>
    /// <returns>How long to wait for it; zero to serve the server's segment at once.</returns>
    public static TimeSpan Hold(DateTime now, DateTime due, DateTime? readyAt)
    {
        // A run that should have had it for a while has stalled.
        if (readyAt is not { } ready || ready < now - Overdue)
        {
            return TimeSpan.Zero;
        }

        var latest = due == DateTime.MaxValue ? now + MaxHold : due - Margin;
        if (ready > latest || latest <= now)
        {
            return TimeSpan.Zero;
        }

        // A segment that is not there a little after it was expected is not worth more of the player's
        // buffer: the next request has the more of it to wait with.
        var hold = (ready + Late < latest ? ready + Late : latest) - now;
        return hold > MaxHold ? MaxHold : hold;
    }
}
