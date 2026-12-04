using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// The server's transcode manager, with HLS transcodes that ask for 60 fps fed interpolated video.
/// </summary>
/// <remarks>
/// Everything else passes through to the server's own implementation. A transcode that cannot be
/// interpolated starts as the server built it.
/// </remarks>
internal sealed class InterpolatingTranscodeManager : ITranscodeManager, IDisposable
{
    private readonly ITranscodeManager _inner;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IServerConfigurationManager _configurationManager;
    private readonly ILogger<InterpolatingTranscodeManager> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="InterpolatingTranscodeManager"/> class.
    /// </summary>
    /// <param name="inner">The server's transcode manager.</param>
    /// <param name="mediaEncoder">The media encoder, for the ffmpeg path.</param>
    /// <param name="configurationManager">The server configuration, for the VA-API device.</param>
    /// <param name="logger">The logger.</param>
    public InterpolatingTranscodeManager(
        ITranscodeManager inner,
        IMediaEncoder mediaEncoder,
        IServerConfigurationManager configurationManager,
        ILogger<InterpolatingTranscodeManager> logger)
    {
        _inner = inner;
        _mediaEncoder = mediaEncoder;
        _configurationManager = configurationManager;
        _logger = logger;
        _logger.LogInformation("Transcodes asking for {FrameRate} fps are interpolated; runtime installed: {Installed}", InterpolationRequest.TargetFrameRate, InterpolationRuntime.IsInstalled);
    }

    /// <inheritdoc />
    public TranscodingJob? GetTranscodingJob(string playSessionId) => _inner.GetTranscodingJob(playSessionId);

    /// <inheritdoc />
    public TranscodingJob? GetTranscodingJob(string path, TranscodingJobType type) => _inner.GetTranscodingJob(path, type);

    /// <inheritdoc />
    public void PingTranscodingJob(string playSessionId, bool? isUserPaused) => _inner.PingTranscodingJob(playSessionId, isUserPaused);

    /// <inheritdoc />
    public Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles)
        => _inner.KillTranscodingJobs(deviceId, playSessionId, deleteFiles);

    /// <inheritdoc />
    public void ReportTranscodingProgress(TranscodingJob job, StreamState state, TimeSpan? transcodingPosition, float? framerate, double? percentComplete, long? bytesTranscoded, int? bitRate)
        => _inner.ReportTranscodingProgress(job, state, transcodingPosition, framerate, percentComplete, bytesTranscoded, bitRate);

    /// <inheritdoc />
    public TranscodingJob? OnTranscodeBeginRequest(string path, TranscodingJobType type) => _inner.OnTranscodeBeginRequest(path, type);

    /// <inheritdoc />
    public void OnTranscodeEndRequest(TranscodingJob job) => _inner.OnTranscodeEndRequest(job);

    /// <inheritdoc />
    public ValueTask<IDisposable> LockAsync(string outputPath, CancellationToken cancellationToken) => _inner.LockAsync(outputPath, cancellationToken);

    /// <inheritdoc />
    public async Task<TranscodingJob> StartFfMpeg(
        StreamState state,
        string outputPath,
        string commandLineArguments,
        Guid userId,
        TranscodingJobType transcodingJobType,
        CancellationTokenSource cancellationTokenSource,
        string? workingDirectory = null)
    {
        var (pipeline, arguments) = transcodingJobType == TranscodingJobType.Hls && InterpolationRequest.IsRequested(state.BaseRequest.Framerate)
            ? StartPipeline(state, outputPath, commandLineArguments)
            : (null, commandLineArguments);
        try
        {
            var job = await _inner.StartFfMpeg(state, outputPath, arguments, userId, transcodingJobType, cancellationTokenSource, workingDirectory)
                .ConfigureAwait(false);
            pipeline?.StopAfter(job.Process);
            return job;
        }
        catch
        {
            pipeline?.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose() => (_inner as IDisposable)?.Dispose();

    // Starts the interpolation and returns the command pointed at it, or the command unchanged and says why not.
    private (InterpolationPipeline? Pipeline, string Arguments) StartPipeline(StreamState state, string outputPath, string commandLineArguments)
    {
        var command = FfmpegCommand.Parse(commandLineArguments);
        if (!InterpolationRuntime.IsInstalled)
        {
            _logger.LogWarning("Not interpolating {Path}: the runtime is missing from {Executable}", state.MediaPath, InterpolationRuntime.Executable);
            return (null, commandLineArguments);
        }

        if (!InterpolationPlan.TryCreate(state, command, out var plan, out var reason))
        {
            _logger.LogInformation("Not interpolating {Path}: {Reason}", state.MediaPath, reason);
            return (null, commandLineArguments);
        }

        var fifoPath = Path.Combine(
            Path.GetDirectoryName(outputPath) ?? string.Empty,
            Path.GetFileNameWithoutExtension(outputPath) + "." + Guid.NewGuid().ToString("N") + ".smoothmotion");
        InterpolationPipeline pipeline;
        try
        {
            pipeline = InterpolationPipeline.Start(plan, fifoPath, _mediaEncoder.EncoderPath, _logger);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            _logger.LogWarning(ex, "Not interpolating {Path}: the pipeline did not start", state.MediaPath);
            return (null, commandLineArguments);
        }

        var arguments = plan.Rewrite(command, fifoPath, _configurationManager.GetEncodingOptions().VaapiDevice);
        _logger.LogInformation(
            "Interpolating {Path} from {SourceRate} to {TargetRate} fps at {Width}x{Height}, starting at {Seek}",
            state.MediaPath,
            plan.SourceRate,
            plan.TargetRate,
            plan.Width,
            plan.Height,
            plan.Seek ?? "0");
        return (pipeline, arguments);
    }
}
