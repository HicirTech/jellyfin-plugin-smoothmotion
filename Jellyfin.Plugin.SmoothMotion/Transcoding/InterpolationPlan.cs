using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// How one transcode is interpolated: which video the worker decodes, from where, at which size and rates.
/// </summary>
/// <param name="InputPath">The source file.</param>
/// <param name="Seek">The position the transcode starts at, as ffmpeg writes it, or <c>null</c> for the start.</param>
/// <param name="VideoIndex">The index of the video stream in the source.</param>
/// <param name="Width">The output width.</param>
/// <param name="Height">The output height.</param>
/// <param name="SourceRate">The source frame rate.</param>
internal sealed partial record InterpolationPlan(string InputPath, string? Seek, int VideoIndex, int Width, int Height, FrameRate SourceRate)
{
    // 1080p at twice its rate is the largest load measured to keep up in real time.
    private const int MaxPixels = 1920 * 1080;

    // A worker that sends nothing for this long has stopped; ffmpeg takes microseconds.
    private const string ReadTimeout = "30000000";

    // By default ffmpeg reads five seconds of an input before it starts, which the worker needs about four
    // seconds to produce. Half a second of the stream carries its parameters and frame rate.
    private const string ProbeDuration = "500000";
    private const string ProbeBytes = "2000000";

    // The options that choose how the server decodes its input. The interpolated video gets the same,
    // so the server's filters receive the kind of frames they were built for.
    private static readonly string[] DecodingOptions = ["-hwaccel", "-hwaccel_output_format", "-hwaccel_device"];

    /// <summary>
    /// Gets the frame rate of the interpolated video.
    /// </summary>
    public FrameRate TargetRate => SourceRate.Smooth;

    private string VideoMap => "0:" + VideoIndex.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Plans the interpolation of a transcode the server is about to start.
    /// </summary>
    /// <param name="state">The stream state the server built the command from.</param>
    /// <param name="command">The server's ffmpeg command.</param>
    /// <param name="plan">The plan, when the transcode can be interpolated.</param>
    /// <param name="reason">Why it cannot, otherwise.</param>
    /// <returns><c>true</c> when the transcode can be interpolated.</returns>
    public static bool TryCreate(StreamState state, FfmpegCommand command, [NotNullWhen(true)] out InterpolationPlan? plan, out string reason)
    {
        plan = null;
        var video = state.VideoStream;
        if (video is null || !state.IsOutputVideo)
        {
            reason = "the stream has no video";
            return false;
        }

        if (!InterpolationRequest.CanInterpolate(video) || InterpolationRequest.SourceRate(video) is not { } rate)
        {
            reason = "the source is already 60 fps, interlaced, stored turned or deeper than 8 bits";
            return false;
        }

        if (state.InputProtocol != MediaProtocol.File || string.IsNullOrEmpty(state.MediaPath))
        {
            reason = "the source is not a local file";
            return false;
        }

        // A single input and a plain filter chain: burned-in subtitles add inputs or a filter graph.
        if (command.CountOf("-i") != 1 || command.Contains("-filter_complex")
            || command.ValueOf("-vf")?.Contains("subtitles", StringComparison.Ordinal) == true)
        {
            reason = "the transcode burns in subtitles";
            return false;
        }

        // VA-API decodes any codec the device knows; other hardware decoders are chosen per source codec
        // and would not fit the interpolated video.
        if (command.ValueOf("-hwaccel") is { } hwaccel && hwaccel != "vaapi")
        {
            reason = "the server decodes with " + hwaccel;
            return false;
        }

        if (!command.Contains("-map", "0:" + video.Index.ToString(CultureInfo.InvariantCulture)))
        {
            reason = "the command does not map the video stream";
            return false;
        }

        var request = state.BaseRequest;
        var (width, height) = EncodingHelper.GetFixedOutputSize(video.Width, video.Height, request.Width, request.Height, request.MaxWidth, request.MaxHeight);
        width ??= video.Width;
        height ??= video.Height;
        if (width is not { } outputWidth || height is not { } outputHeight)
        {
            reason = "the source size is unknown";
            return false;
        }

        if (outputWidth * outputHeight > MaxPixels)
        {
            reason = "the output is larger than 1080p";
            return false;
        }

        plan = new InterpolationPlan(state.MediaPath, command.ValueOf("-ss"), video.Index, Even(outputWidth), Even(outputHeight), FrameRate.FromRate(rate));
        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// Gets the job the worker runs for this plan.
    /// </summary>
    /// <param name="source">Where the worker downloads the source.</param>
    /// <param name="client">The device that plays it.</param>
    /// <returns>The job.</returns>
    public InterpolationJob ToJob(Uri source, string client)
        => new(source, Seek, VideoIndex, Width, Height, SourceRate.ToString(), TargetRate.ToString(), client);

    /// <summary>
    /// Changes the server's command to take its video from the worker instead of the source.
    /// Audio, subtitles, filters and the output settings stay as the server chose them.
    /// </summary>
    /// <param name="command">The server's ffmpeg command, changed in place.</param>
    /// <param name="stream">The address the worker streams the interpolated video from.</param>
    /// <param name="firstFrame">The source's timestamp of the first frame the worker decodes, in seconds.</param>
    /// <returns>The new command line.</returns>
    public string Rewrite(FfmpegCommand command, Uri stream, decimal firstFrame)
    {
        var input = new List<string>();
        foreach (var option in DecodingOptions)
        {
            if (command.ValueOf(option) is { } value)
            {
                input.AddRange([option, value]);
            }
        }

        // With -copyts the output keeps the source's timestamps; the worker's stream starts at zero.
        if (firstFrame != 0 && command.Contains("-copyts"))
        {
            input.AddRange(["-itsoffset", firstFrame.ToString("0.######", CultureInfo.InvariantCulture)]);
        }

        input.AddRange(
        [
            "-f", "mpegts", "-analyzeduration", ProbeDuration, "-probesize", ProbeBytes, "-rw_timeout", ReadTimeout,
            "-i", FfmpegCommand.Quote(stream.AbsoluteUri)
        ]);
        command.InsertAfterValueOf("-i", [.. input]);
        command.ReplacePair("-map", VideoMap, "1:0");

        // The worker's stream already has the target rate; the server's rate conversion would only retime
        // it: 59.94 fps on a 60 fps grid repeats a frame every 17 seconds.
        RemoveRateConversion(command);
        return command.ToString();
    }

    /// <summary>
    /// Takes the server's rate conversion, an output rate and an fps filter, out of a command.
    /// </summary>
    /// <param name="command">The server's ffmpeg command, changed in place.</param>
    public static void RemoveRateConversion(FfmpegCommand command)
    {
        command.RemoveWithValue("-r");
        command.EditValue("-vf", WithoutRateConversion);
        if (command.ValueOf("-vf")?.Length == 0)
        {
            command.RemoveWithValue("-vf");
        }
    }

    private static int Even(int value) => value - (value % 2);

    // Filters are separated by commas that are not escaped; filter arguments escape theirs.
    private static string WithoutRateConversion(string filters)
        => string.Join(',', FilterSeparator().Split(filters).Where(filter => !filter.StartsWith("fps=", StringComparison.Ordinal)));

    [GeneratedRegex(@"(?<!\\),")]
    private static partial Regex FilterSeparator();
}
