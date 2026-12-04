using System;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// What an interpolated run has made at one moment.
/// </summary>
/// <param name="Start">The segment the run started at.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="Next">The first segment it has not finished.</param>
/// <param name="FirstAt">When its first segment was finished, if it was.</param>
/// <param name="LastAt">When its latest segment was finished, if one was.</param>
/// <param name="Ended">Whether its process has ended.</param>
internal readonly record struct RunState(int Start, DateTime StartedAt, int Next, DateTime? FirstAt, DateTime? LastAt, bool Ended)
{
    /// <summary>
    /// Estimates when the run finishes a segment.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <param name="segmentsPerSecond">How fast runs make segments, for a run that has not made two yet.</param>
    /// <param name="firstSegment">How long runs take to finish their first segment.</param>
    /// <returns>The time, or <c>null</c> when the run will not make the segment.</returns>
    public DateTime? EstimateReadyAt(int segment, double segmentsPerSecond, TimeSpan firstSegment)
    {
        if (segment < Start || (Ended && segment >= Next))
        {
            return null;
        }

        if (LastAt is not { } last || FirstAt is not { } first)
        {
            return StartedAt + firstSegment + TimeSpan.FromSeconds((segment - Start) / segmentsPerSecond);
        }

        if (segment < Next)
        {
            return last;
        }

        var made = Next - 1 - Start;
        var rate = made > 0 && last > first ? made / (last - first).TotalSeconds : segmentsPerSecond;
        return last + TimeSpan.FromSeconds((segment - Next + 1) / rate);
    }
}
