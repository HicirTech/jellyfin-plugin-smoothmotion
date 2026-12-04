using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// How one transcode is interpolated: which video to decode, from where, at which size and rates.
/// </summary>
/// <param name="InputPath">The source file.</param>
/// <param name="Seek">The position the transcode starts at, as ffmpeg writes it, or <c>null</c> for the start.</param>
/// <param name="VideoIndex">The index of the video stream in the source.</param>
/// <param name="Width">The output width.</param>
/// <param name="Height">The output height.</param>
/// <param name="SourceRate">The source frame rate.</param>
internal sealed record InterpolationPlan(string InputPath, string? Seek, int VideoIndex, int Width, int Height, FrameRate SourceRate)
{
    // 1080p at twice its rate is the largest load measured to keep up in real time.
    private const int MaxPixels = 1920 * 1080;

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
            reason = "the source is already 60 fps, interlaced or deeper than 8 bits";
            return false;
        }

        if (state.InputProtocol != MediaProtocol.File || string.IsNullOrEmpty(state.MediaPath))
        {
            reason = "the source is not a local file";
            return false;
        }

        // A single input and a plain filter chain: burned-in subtitles add inputs or overlay filters.
        if (command.CountOf("-i") != 1 || command.Contains("-filter_complex") || command.ValueOf("-vf") is not { } filters
            || filters.Contains("subtitles", System.StringComparison.Ordinal))
        {
            reason = "the transcode burns in subtitles";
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
    /// Gets the command that decodes the source to raw frames at the output size on standard output.
    /// </summary>
    /// <param name="ffmpegPath">The ffmpeg the server uses.</param>
    /// <returns>The program and its arguments.</returns>
    public IReadOnlyList<string> DecoderCommand(string ffmpegPath)
    {
        var command = new List<string> { ffmpegPath, "-nostdin", "-hide_banner", "-loglevel", "error" };
        if (Seek is not null)
        {
            command.AddRange(["-ss", Seek]);
        }

        command.AddRange(
        [
            "-i", "file:" + InputPath, "-map", VideoMap, "-an", "-sn", "-dn",
            "-vf", Invariant($"scale={Width}:{Height}:flags=bicubic,format=yuv420p"),
            "-fps_mode", "cfr", "-r", SourceRate.ToString(), "-f", "rawvideo", "pipe:1"
        ]);
        return command;
    }

    /// <summary>
    /// Gets the command that interpolates raw frames from standard input to standard output.
    /// </summary>
    /// <param name="executable">The interpolator.</param>
    /// <param name="mvTools">The MVTools library it loads.</param>
    /// <returns>The program and its arguments.</returns>
    public IReadOnlyList<string> InterpolatorCommand(string executable, string mvTools)
        => [executable, Invariant($"{Width}"), Invariant($"{Height}"), Invariant($"{SourceRate.Numerator}"), Invariant($"{SourceRate.Denominator}"),
            Invariant($"{TargetRate.Numerator}"), Invariant($"{TargetRate.Denominator}"), mvTools];

    /// <summary>
    /// Changes the server's command to read the interpolated video from a pipe instead of decoding the source.
    /// Audio, subtitles and the output settings stay as the server chose them.
    /// </summary>
    /// <param name="command">The server's ffmpeg command, changed in place.</param>
    /// <param name="pipePath">The named pipe the interpolated frames arrive on.</param>
    /// <param name="vaapiDevicePath">The VA-API device the server is configured with.</param>
    /// <returns>The new command line.</returns>
    public string Rewrite(FfmpegCommand command, string pipePath, string vaapiDevicePath)
    {
        var input = new List<string>
        {
            "-f", "rawvideo", "-pix_fmt", "yuv420p", "-video_size", Invariant($"{Width}x{Height}"), "-framerate", TargetRate.ToString()
        };

        // With -copyts the output keeps the source's timestamps, which start at the seek position.
        if (Seek is not null && command.Contains("-copyts"))
        {
            input.AddRange(["-itsoffset", Seek]);
        }

        input.AddRange(["-i", FfmpegCommand.Quote(pipePath)]);
        command.InsertAfterValueOf("-i", [.. input]);
        command.ReplacePair("-map", VideoMap, "1:0");

        // The frames already come at the target rate; an output rate would only retime them.
        command.RemoveWithValue("-r");

        var encoder = command.ValueOf("-codec:v:0") ?? command.ValueOf("-c:v");
        if (encoder?.EndsWith("_vaapi", System.StringComparison.Ordinal) == true)
        {
            // The frames arrive in memory and the encoder takes them on a VA-API device, which is not
            // always the device the server's filters run on (that is Vulkan on AMD), and not always named.
            command.SetValueOf("-vf", FfmpegCommand.Quote("format=nv12,hwupload"));
            if (VaapiDevice(command) is { } device)
            {
                if (!command.SetValueOf("-filter_hw_device", device))
                {
                    command.Prepend("-filter_hw_device", device);
                }
            }
            else
            {
                command.RemoveWithValue("-filter_hw_device");
                command.Prepend("-vaapi_device", vaapiDevicePath);
            }
        }
        else
        {
            command.SetValueOf("-vf", FfmpegCommand.Quote("format=yuv420p"));
        }

        return command.ToString();
    }

    private static int Even(int value) => value - (value % 2);

    private static string Invariant(System.FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    // The name in "-init_hw_device vaapi=va@dr" or "-init_hw_device vaapi=va:/dev/dri/renderD128".
    private static string? VaapiDevice(FfmpegCommand command)
        => command.ValuesOf("-init_hw_device")
            .Where(value => value.StartsWith("vaapi=", System.StringComparison.Ordinal))
            .Select(value => value["vaapi=".Length..].Split('@', ':')[0])
            .FirstOrDefault(name => name.Length > 0);
}
