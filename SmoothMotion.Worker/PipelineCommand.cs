using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SmoothMotion.Worker;

/// <summary>
/// The shell pipeline that turns a job into an MPEG-TS stream on standard output:
/// decode the source, interpolate, encode.
/// </summary>
internal static class PipelineCommand
{
    // ffmpeg takes microseconds; a source that sends nothing for this long has gone away.
    private const string ReadTimeout = "30000000";

    // The server encodes the stream once more, so this generation stays close to lossless.
    private const string HardwareQuality = "20";
    private const string SoftwareQuality = "16";

    // Two seconds at 60 fps between keyframes; the stream is only ever read from its start.
    private const string KeyframeInterval = "120";

    /// <summary>
    /// Gets the shell script that runs the job.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <param name="options">The worker settings.</param>
    /// <returns>The script for <c>sh -c</c>.</returns>
    public static string Script(JobRequest job, WorkerOptions options)
        => string.Join(" | ", Shell(Decoder(job, options)), Shell(Interpolator(job, options)), Shell(Encoder(job, options)));

    /// <summary>
    /// Gets the command that decodes the source to raw frames at the output size and the source rate.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <param name="options">The worker settings.</param>
    /// <returns>The program and its arguments.</returns>
    public static IReadOnlyList<string> Decoder(JobRequest job, WorkerOptions options)
    {
        var command = new List<string> { options.Ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error" };
        if (options.VaapiDevice is not null)
        {
            // Decoded frames come back to memory; a codec the device cannot decode falls back to software.
            command.AddRange(["-hwaccel", "vaapi", "-hwaccel_device", options.VaapiDevice]);
        }

        if (job.Seek is not null)
        {
            command.AddRange(["-ss", job.Seek]);
        }

        command.AddRange(
        [
            "-rw_timeout", ReadTimeout, "-i", job.Source.AbsoluteUri, "-map", Invariant($"0:{job.VideoIndex}"), "-an", "-sn", "-dn",
            "-vf", Invariant($"scale={job.Width}:{job.Height}:flags=bicubic,format=yuv420p"),
            "-fps_mode", "cfr", "-r", job.SourceRate, "-f", "rawvideo", "pipe:1"
        ]);
        return command;
    }

    /// <summary>
    /// Gets the command that interpolates raw frames from standard input to standard output.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <param name="options">The worker settings.</param>
    /// <returns>The program and its arguments.</returns>
    public static IReadOnlyList<string> Interpolator(JobRequest job, WorkerOptions options)
    {
        var (sourceNumerator, sourceDenominator) = JobRequest.Parts(job.SourceRate);
        var (targetNumerator, targetDenominator) = JobRequest.Parts(job.TargetRate);
        return
        [
            RuntimeFile(options, "smoothmotion-interp"), Invariant($"{job.Width}"), Invariant($"{job.Height}"),
            sourceNumerator, sourceDenominator, targetNumerator, targetDenominator, RuntimeFile(options, "mvtools.so")
        ];
    }

    /// <summary>
    /// Gets the command that encodes the interpolated frames to MPEG-TS whose timestamps start at zero.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <param name="options">The worker settings.</param>
    /// <returns>The program and its arguments.</returns>
    public static IReadOnlyList<string> Encoder(JobRequest job, WorkerOptions options)
    {
        var command = new List<string>
        {
            options.Ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error",
            "-f", "rawvideo", "-pix_fmt", "yuv420p", "-video_size", Invariant($"{job.Width}x{job.Height}"), "-framerate", job.TargetRate, "-i", "pipe:0"
        };
        command.AddRange(options.VaapiDevice is not null
            ? ["-vaapi_device", options.VaapiDevice, "-vf", "format=nv12,hwupload", "-c:v", "hevc_vaapi", "-rc_mode", "CQP", "-qp", HardwareQuality]
            : ["-c:v", "libx264", "-preset", "veryfast", "-crf", SoftwareQuality]);
        command.AddRange(["-g", KeyframeInterval, "-f", "mpegts", "-muxdelay", "0", "-muxpreload", "0", "pipe:1"]);
        return command;
    }

    // Single quotes keep everything literal; a quote inside ends the quoting, adds an escaped one and resumes.
    private static string Shell(IEnumerable<string> words)
        => string.Join(' ', words.Select(word => "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'"));

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    // The worker runs in a Linux container, whatever system builds or tests it.
    private static string RuntimeFile(WorkerOptions options, string name) => options.Runtime.TrimEnd('/') + "/" + name;
}
