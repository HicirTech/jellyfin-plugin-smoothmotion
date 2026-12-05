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

    // The muxer starts a new segment only at a keyframe that comes -hls_time or more after a transcode's
    // first packet, and a transcode that starts between two frames has a first segment shorter than the
    // playlist's. Measured: 59 of 60 frames, 0.984 s, were not cut off, and every file after that held the
    // segment that follows its own. Half a segment is less than any transcode starts with; keyframes come
    // only where they are forced, so no segment gets cut in two.
    private const int ShortestSegmentShare = 2;

    // The sample rate browsers and AAC in MPEG-TS take whatever the source has.
    private const int AudioRate = 48000;

    /// <summary>
    /// Gets the server's command for the source as it is: at the source's frame rate, with its keyframes
    /// where the playlist puts its segments, each segment appearing only once it is complete, and a quick stop.
    /// </summary>
    /// <param name="setup">How the session is transcoded, with the command the server built.</param>
    /// <returns>The command line for the server's transcode.</returns>
    public static string ForServer(SessionSetup setup)
    {
        var timing = setup.Timing;
        var command = FfmpegCommand.Parse(setup.Template);
        var start = StartNumber(command);

        // The server would show every frame twice to reach 60 fps, which halves how fast it transcodes
        // and shows nothing more.
        InterpolationPlan.RemoveRateConversion(command);
        command.EditValue("-force_key_frames:0", _ => timing.KeyframesFrom(start));
        CutAtEveryKeyframe(command, timing);
        StartAudioWithThePicture(command);

        // For a segment in a video's last five seconds the server seeks to five seconds before the end
        // instead, so that its ffmpeg has something to write, and numbers what it writes from the segment.
        // A player takes that as its last segments and ends. Cut down to what lies after the segment's
        // start, such a transcode can be left with nothing, and the player waits for its last segment.
        if (SeeksTo(command, timing, start))
        {
            KeepVideoWhole(command, setup.Plan.SourceRate, timing.KnownFirstFrameOf(start));
            KeepAudioWhole(command, timing.SourceTimeOf(start), setup.Runtime - timing.StartOf(start));
        }
        else
        {
            KeepAudioWhole(command, null, null);
        }

        FinishSegmentsBeforeNamingThem(command);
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
        var length = count * setup.Timing.Length;
        var left = setup.Runtime - setup.Timing.StartOf(segment);
        StartAt(command, setup.Timing, segment, folder, left < length ? left : length);
        InterpolationPlan.RemoveRateConversion(command);
        KeepVideoWhole(command, setup.Plan.SourceRate, setup.Timing.KnownFirstFrameOf(segment));
        command.InsertBefore("-i", "-t", length.ToString("0.###", CultureInfo.InvariantCulture));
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
        StartAt(command, timing, segment, folder, setup.Runtime - timing.StartOf(segment));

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
    private static void StartAt(FfmpegCommand command, SegmentTiming timing, int segment, string folder, decimal? videoLeft)
    {
        var seek = timing.SeekTo(segment);
        if (!command.EditValue("-ss", _ => seek))
        {
            command.InsertBefore("-i", "-ss", seek);
        }

        command.EditValue("-start_number", _ => segment.ToString(CultureInfo.InvariantCulture));
        command.EditValue("-force_key_frames:0", _ => timing.KeyframesFrom(segment));
        CutAtEveryKeyframe(command, timing);
        StartAudioWithThePicture(command);
        KeepAudioWhole(command, timing.SourceTimeOf(segment), videoLeft);
        DropAudioBefore(command, timing.StartOf(segment));
        command.EditValue("-hls_segment_filename", path => InFolder(folder, path));
        command.EditLast(path => InFolder(folder, path));
        FinishSegmentsBeforeNamingThem(command);
    }

    // Gets whether a command of the server's seeks to the segment it numbers from: to within half a
    // segment of its start, as the server writes the position in milliseconds.
    private static bool SeeksTo(FfmpegCommand command, SegmentTiming timing, int segment)
        => command.ValueOf("-ss") is { } seek
            ? TimeSpan.TryParse(seek, CultureInfo.InvariantCulture, out var position)
                && Math.Abs((decimal)position.TotalSeconds - timing.StartOf(segment)) < timing.Length / 2
            : segment == 0;

    private static void CutAtEveryKeyframe(FfmpegCommand command, SegmentTiming timing)
        => command.EditValue("-hls_time", _ => (timing.Length / ShortestSegmentShare).ToString("0.###", CultureInfo.InvariantCulture));

    // The muxer gives a segment the audio from its keyframe's decode time on. With B-frames that is a frame
    // before the keyframe is shown: a frame of the source in one track, of the interpolated video in the
    // other, so where a player went from one track to the other two frames of audio were missing. Without
    // B-frames a segment's audio starts with its picture in every transcode.
    private static void StartAudioWithThePicture(FfmpegCommand command)
    {
        if (!command.EditValue("-bf", _ => "0") && !command.EditValue("-bf:v:0", _ => "0")
            && !command.InsertAfterValueOf("-codec:v:0", "-bf:v:0", "0"))
        {
            command.InsertBefore("-y", "-bf:v:0", "0");
        }
    }

    // A transcode that seeks into a source without an index of its keyframes, a transport stream, gets
    // its first picture from the next keyframe, which can be seconds after its start; measured, a player
    // that had jumped there stood still for those seconds. The filter repeats that picture from the start
    // on, as the worker does for the interpolated video, and fills later gaps the same way. Frames that
    // come at the source's rate pass as they are.
    private static void KeepVideoWhole(FfmpegCommand command, FrameRate rate, decimal? firstFrame)
    {
        if (firstFrame is not { } start)
        {
            return;
        }

        var filter = string.Create(CultureInfo.InvariantCulture, $"fps={rate}:start_time={start:0.######}");
        if (!command.EditValue("-vf", chain => filter + "," + chain))
        {
            command.InsertBefore("-y", "-vf", filter);
        }
    }

    // hls.js stops loading where two segments in a row have video and no audio, and gives up where the
    // first segments have none. Measured with the one-second segments of these playbacks: a video whose
    // audio ends four seconds before it, one whose audio starts four seconds into it and one with five
    // seconds of damaged data did not play on, though the file itself did. So the audio, which these
    // playbacks have the server encode, starts where the transcode does, has its gaps filled with silence
    // and is padded to as long as the video goes on.
    private static void KeepAudioWhole(FfmpegCommand command, decimal? start, decimal? videoLeft)
    {
        if (command.ValueOf("-codec:a:0") is null or "copy")
        {
            return;
        }

        // The filter counts its first timestamp in samples, so it is given the rate to count at.
        var filters = start is { } seconds
            ? string.Create(CultureInfo.InvariantCulture, $"aresample=sample_rate={AudioRate}:async=1:first_pts={Math.Round(seconds * AudioRate)}")
            : "aresample=async=1";
        if (videoLeft is > 0)
        {
            filters += ",apad=whole_dur=" + videoLeft.Value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        if (!command.EditValue("-af", chain => chain + "," + filters))
        {
            command.InsertAfterValueOf("-codec:a:0", "-af", filters);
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
