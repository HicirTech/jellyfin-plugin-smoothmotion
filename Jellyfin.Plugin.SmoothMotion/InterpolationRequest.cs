using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.SmoothMotion;

/// <summary>
/// What marks a playback request as one for interpolated 60 fps video, and which videos qualify.
/// </summary>
internal static class InterpolationRequest
{
    /// <summary>
    /// The frame rate interpolated video plays at. It is also the Framerate value of a stream URL that asks for it.
    /// </summary>
    public const int TargetFrameRate = 60;

    // The web client's quality list can only pass on a bitrate, so the choice travels as a bitrate
    // whose last four digits are 6060. Web/client.js offers 20,006,060.
    private const long MarkerModulus = 10_000;
    private const long MarkerRemainder = 6_060;

    // 59.94 fps video already plays at 60.
    private const float SmoothFrameRate = 59;

    // MVTools runs on 8-bit video.
    private const int MaxBitDepth = 8;

    /// <summary>
    /// Gets a value indicating whether a requested maximum bitrate carries the interpolation marker.
    /// </summary>
    /// <param name="bitrate">The maximum streaming bitrate from the request.</param>
    /// <returns><c>true</c> when the request asks for interpolated video.</returns>
    public static bool IsMarked(long bitrate) => bitrate > 0 && bitrate % MarkerModulus == MarkerRemainder;

    /// <summary>
    /// Gets a value indicating whether a stream URL asks for interpolated video.
    /// </summary>
    /// <param name="framerate">The Framerate parameter of the stream URL.</param>
    /// <returns><c>true</c> when the stream should play at <see cref="TargetFrameRate"/>.</returns>
    public static bool IsRequested(float? framerate) => framerate >= SmoothFrameRate;

    /// <summary>
    /// Gets a value indicating whether a video stream plays below 60 fps and can be interpolated.
    /// </summary>
    /// <remarks>
    /// Video that is stored turned, as a phone held upright records it, is left alone: the worker turns it
    /// as it decodes, and the server's filters, which turn the source, would turn its frames once more.
    /// </remarks>
    /// <param name="video">The video stream.</param>
    /// <returns><c>true</c> when the stream qualifies.</returns>
    public static bool CanInterpolate(MediaStream video)
        => video.Type == MediaStreamType.Video
            && SourceRate(video) < SmoothFrameRate
            && !video.IsInterlaced
            && (video.BitDepth ?? MaxBitDepth) <= MaxBitDepth
            && (video.Rotation ?? 0) == 0;

    /// <summary>
    /// Gets the frame rate a video stream plays at, if it is known.
    /// </summary>
    /// <param name="video">The video stream.</param>
    /// <returns>The frame rate.</returns>
    public static float? SourceRate(MediaStream video) => video.AverageFrameRate ?? video.RealFrameRate;
}
