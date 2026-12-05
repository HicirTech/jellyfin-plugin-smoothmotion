namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// How an interpolated session is transcoded, as the server's latest command for it has it.
/// </summary>
/// <param name="Plan">What the worker interpolates.</param>
/// <param name="Template">The server's command, which interpolated runs are built from.</param>
/// <param name="Timing">Where the playlist's segments start.</param>
/// <param name="LastSegment">The playlist's last segment.</param>
/// <param name="Runtime">The length of the video in seconds, or <c>null</c> when the server does not know it.</param>
/// <param name="Extension">The extension of a segment's file, with its dot.</param>
/// <param name="PixelAspect">The pixel shape the server's track has, or <c>null</c> when it has none.</param>
internal sealed record SessionSetup(InterpolationPlan Plan, string Template, SegmentTiming Timing, int LastSegment, decimal? Runtime, string Extension, string? PixelAspect)
{
    // The server starts no transcode in a video's last seconds, so that its ffmpeg has something to write.
    private const decimal ServerEndSeconds = 5;

    /// <summary>
    /// Gets whether the server, asked to start its transcode at a segment, seeks to before it: to five
    /// seconds before the end of the video for a segment that starts later.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <returns><c>true</c> when the server's transcode would not start where a transcode of the plugin's does.</returns>
    public bool ServerSeeksBefore(int segment) => Runtime is { } runtime && Timing.StartOf(segment) > runtime - ServerEndSeconds;
}
