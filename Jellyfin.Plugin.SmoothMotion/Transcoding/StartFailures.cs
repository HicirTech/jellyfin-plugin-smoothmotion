using System;
using System.Collections.Concurrent;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// The videos whose transcode for an interpolated playback did not start. For a while after that they
/// play as they would without the plugin.
/// </summary>
/// <remarks>
/// An interpolated playback rules out direct play, so a video the server cannot transcode would not play
/// at all, though its file plays. The web client answers a playback that fails with another request for
/// the same video at once, direct play ruled out again; the first request after a failure gets it back.
/// </remarks>
internal sealed class StartFailures
{
    // An entry is some tens of bytes; past this many the oldest are of no use anyway.
    private const int MaxEntries = 1000;

    // Long enough not to fail on every play of the video, short enough to try again once what kept the
    // transcode from starting may have passed.
    private static readonly TimeSpan Remembered = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<Guid, (DateTime At, bool Answered)> _failures = new();

    /// <summary>
    /// Notes that a video's transcode did not start.
    /// </summary>
    /// <param name="item">The video.</param>
    /// <param name="now">The time.</param>
    public void Add(Guid item, DateTime now)
    {
        if (_failures.Count >= MaxEntries)
        {
            _failures.Clear();
        }

        _failures[item] = (now, false);
    }

    /// <summary>
    /// Gets whether a video's transcode did not start a short while ago.
    /// </summary>
    /// <param name="item">The video.</param>
    /// <param name="now">The time.</param>
    /// <param name="first">Whether this is the first time since then that it is asked for.</param>
    /// <returns><c>true</c> when the video should play without interpolation.</returns>
    public bool Find(Guid item, DateTime now, out bool first)
    {
        first = false;
        while (_failures.TryGetValue(item, out var failure))
        {
            if (now - failure.At >= Remembered)
            {
                _failures.TryRemove(new(item, failure));
                return false;
            }

            if (failure.Answered || _failures.TryUpdate(item, failure with { Answered = true }, failure))
            {
                first = !failure.Answered;
                return true;
            }
        }

        return false;
    }
}
