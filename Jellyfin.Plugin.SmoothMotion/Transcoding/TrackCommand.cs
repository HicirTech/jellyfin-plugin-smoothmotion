using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// Builds the commands of an interpolated session's two tracks from the command the server built: the
/// transcodes of the source as it is, and the runs that take their video from the worker.
/// </summary>
/// <remarks>
/// Both tracks cut the same segments and encode them with the same settings, so a player can take any
/// segment from either.
/// </remarks>
internal static partial class TrackCommand
{
    // ffmpeg looks for the server's request to stop once per report of its progress, by default every
    // half second; measured, a stop took 130 to 430 ms, and 30 ms with this period.
    private const string StatsPeriod = "0.1";

    // An MP4 segment counts time in units its track's header names, and ffmpeg picks the unit by frame
    // rate: 1/30000 s for the source at 29.97 fps, 1/60000 s for the interpolated video. A player reads
    // every segment with the one header it has, so both tracks get the same unit, one that divides the
    // frame times of every rate from 23.976 to 60 fps.
    private const string TimeScale = "120000";

    /// <summary>
    /// Gets the server's command for the source as it is: at the source's frame rate, with its keyframes
    /// where the playlist puts its segments, each segment appearing only once it is complete, and a quick stop.
    /// </summary>
    /// <param name="commandLine">The command the server built.</param>
    /// <param name="timing">The session's segment timing.</param>
    /// <returns>The command line for the server's transcode.</returns>
    public static string ForServer(string commandLine, SegmentTiming timing)
    {
        var command = FfmpegCommand.Parse(commandLine);

        // The server would show every frame twice to reach 60 fps, which halves how fast it transcodes
        // and shows nothing more.
        InterpolationPlan.RemoveRateConversion(command);
        command.EditValue("-force_key_frames:0", _ => timing.KeyframesFrom(StartNumber(command)));
        FinishSegmentsBeforeNamingThem(command);
        CountTimeAlike(command);
        command.Prepend("-stats_period", StatsPeriod);
        return command.ToString();
    }

    /// <summary>
    /// Gets the command of a pass that transcodes the source as it is from a segment on, where the
    /// server's own transcode has not been: the server's command, started there and writing into a folder
    /// of the plugin's.
    /// </summary>
    /// <param name="setup">How the session is transcoded.</param>
    /// <param name="segment">The segment the pass starts at.</param>
    /// <param name="count">How many segments it makes.</param>
    /// <param name="folder">The folder of the plugin's passes.</param>
    /// <returns>The command line.</returns>
    public static string ForPass(SessionSetup setup, int segment, int count, string folder)
    {
        var command = FfmpegCommand.Parse(setup.Template);
        StartAt(command, setup.Timing, segment, folder);
        InterpolationPlan.RemoveRateConversion(command);
        command.InsertBefore("-i", "-t", (count * setup.Timing.Length).ToString("0.###", CultureInfo.InvariantCulture));
        return command.ToString();
    }

    /// <summary>
    /// Gets the command of an interpolated run: the server's command for the session, started at a segment,
    /// writing into the interpolated track's folder and taking its video from the worker.
    /// </summary>
    /// <param name="setup">How the session is transcoded.</param>
    /// <param name="segment">The segment the run starts at.</param>
    /// <param name="folder">The interpolated track's folder.</param>
    /// <param name="stream">The address the worker streams the run's video from.</param>
    /// <returns>The command line.</returns>
    public static string ForInterpolation(SessionSetup setup, int segment, string folder, Uri stream)
    {
        var timing = setup.Timing;
        var command = FfmpegCommand.Parse(setup.Template);
        StartAt(command, timing, segment, folder);

        // The server's encoder writes the shape of the source's pixels into its stream, and a player must
        // not find another in the next segment.
        if (setup.PixelAspect is { } aspect && !command.EditValue("-vf", filters => "setsar=sar=" + aspect + "," + filters))
        {
            command.InsertBefore("-y", "-vf", "setsar=sar=" + aspect);
        }

        return (setup.Plan with { Seek = timing.SeekTo(segment) }).Rewrite(command, stream, timing.FirstFrameOf(segment));
    }

    /// <summary>
    /// Gets the segment a command starts at.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>The value of <c>-start_number</c>, or 0.</returns>
    public static int StartNumber(FfmpegCommand command)
        => int.TryParse(command.ValueOf("-start_number"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var segment) ? segment : 0;

    // Makes a command of the server's start at a segment and write into another folder, under the same names.
    private static void StartAt(FfmpegCommand command, SegmentTiming timing, int segment, string folder)
    {
        var seek = timing.SeekTo(segment);
        if (!command.EditValue("-ss", _ => seek))
        {
            command.InsertBefore("-i", "-ss", seek);
        }

        command.EditValue("-start_number", _ => segment.ToString(CultureInfo.InvariantCulture));
        command.EditValue("-force_key_frames:0", _ => timing.KeyframesFrom(segment));
        DropAudioBefore(command, timing.StartOf(segment));
        command.EditValue("-hls_segment_filename", path => InFolder(folder, path));
        command.EditValue("-hls_fmp4_init_filename", path => path.Contains('/', StringComparison.Ordinal) ? InFolder(folder, path) : path);
        command.EditLast(path => InFolder(folder, path));
        FinishSegmentsBeforeNamingThem(command);
        CountTimeAlike(command);
    }

    private static void CountTimeAlike(FfmpegCommand command)
    {
        // Only the MP4 muxer has the option; MPEG-TS segments always count in 1/90000 s.
        if (command.ValueOf("-hls_segment_type") == "fmp4"
            && !command.EditValue("-hls_segment_options", options => options + ":video_track_timescale=" + TimeScale))
        {
            command.InsertBefore("-y", "-hls_segment_options", "video_track_timescale=" + TimeScale);
        }
    }

    // With this flag a segment's file has its name only once it is complete, so a segment that exists can
    // be sent as it is.
    private static void FinishSegmentsBeforeNamingThem(FfmpegCommand command)
    {
        if (!command.EditValue("-hls_flags", flags => flags + "+temp_file"))
        {
            command.InsertBefore("-y", "-hls_flags", "temp_file");
        }
    }

    // A copied audio stream starts at the packet before the seek position, so the server drops the packets
    // before it; a transcode that starts elsewhere drops them before its own start.
    private static void DropAudioBefore(FfmpegCommand command, decimal position)
    {
        var seconds = position.ToString("0.###", CultureInfo.InvariantCulture);
        if (!command.EditValue("-bsf:a", filter => AudioDropPosition().Replace(filter, seconds))
            && command.ValueOf("-codec:a:0") == "copy")
        {
            command.InsertAfterValueOf("-codec:a:0", "-bsf:a", "noise=drop='lt(pts*tb\\," + seconds + ")'");
        }
    }

    private static string InFolder(string folder, string path) => folder + "/" + path[(path.LastIndexOf('/') + 1)..];

    [GeneratedRegex(@"(?<=lt\(pts\*tb\\,)[0-9.]+")]
    private static partial Regex AudioDropPosition();
}
