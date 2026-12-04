namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// How an interpolated session is transcoded, as the server's latest command for it has it.
/// </summary>
/// <param name="Plan">What the worker interpolates.</param>
/// <param name="Template">The server's command, which interpolated runs are built from.</param>
/// <param name="Timing">Where the playlist's segments start.</param>
/// <param name="LastSegment">The playlist's last segment.</param>
/// <param name="Extension">The extension of a segment's file, with its dot.</param>
/// <param name="PixelAspect">The pixel shape the server's track has, or <c>null</c> when it has none.</param>
internal sealed record SessionSetup(InterpolationPlan Plan, string Template, SegmentTiming Timing, int LastSegment, string Extension, string? PixelAspect);
