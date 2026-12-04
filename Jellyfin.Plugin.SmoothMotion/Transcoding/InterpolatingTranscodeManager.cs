using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// The server's transcode manager, with HLS transcodes that ask for 60 fps getting an interpolated track
/// beside the server's own.
/// </summary>
/// <remarks>
/// Everything else passes through to the server's own implementation. A transcode that cannot be
/// interpolated starts as the server built it.
/// </remarks>
internal sealed class InterpolatingTranscodeManager : ITranscodeManager, IDisposable
{
    private readonly ITranscodeManager _inner;
    private readonly InterpolatedSessions _sessions;

    /// <summary>
    /// Initializes a new instance of the <see cref="InterpolatingTranscodeManager"/> class.
    /// </summary>
    /// <param name="inner">The server's transcode manager.</param>
    /// <param name="sessions">The interpolated sessions.</param>
    /// <param name="logger">The logger.</param>
    public InterpolatingTranscodeManager(
        ITranscodeManager inner,
        InterpolatedSessions sessions,
        ILogger<InterpolatingTranscodeManager> logger)
    {
        _inner = inner;
        _sessions = sessions;
        logger.LogInformation("Transcodes asking for {FrameRate} fps get an interpolated track", InterpolationRequest.TargetFrameRate);
    }

    /// <inheritdoc />
    public TranscodingJob? GetTranscodingJob(string playSessionId) => _inner.GetTranscodingJob(playSessionId);

    /// <inheritdoc />
    public TranscodingJob? GetTranscodingJob(string path, TranscodingJobType type) => _inner.GetTranscodingJob(path, type);

    /// <inheritdoc />
    public void PingTranscodingJob(string playSessionId, bool? isUserPaused) => _inner.PingTranscodingJob(playSessionId, isUserPaused);

    /// <inheritdoc />
    public async Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles)
    {
        // The server restarts its transcode at a seek and keeps the files; it deletes them when playback
        // stops, a second and a half after it was asked to. The worker is free for the next player at once.
        _sessions.OnServerStopped(deviceId, playSessionId, deleteFiles);
        await _inner.KillTranscodingJobs(deviceId, playSessionId, deleteFiles).ConfigureAwait(false);
    }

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
        if (transcodingJobType != TranscodingJobType.Hls || !InterpolationRequest.IsRequested(state.BaseRequest.Framerate))
        {
            return await _inner.StartFfMpeg(state, outputPath, commandLineArguments, userId, transcodingJobType, cancellationTokenSource, workingDirectory)
                .ConfigureAwait(false);
        }

        var (arguments, session, start) = await _sessions.PrepareAsync(state, outputPath, commandLineArguments, userId, cancellationTokenSource.Token)
            .ConfigureAwait(false);
        var job = await _inner.StartFfMpeg(state, outputPath, arguments, userId, transcodingJobType, cancellationTokenSource, workingDirectory)
            .ConfigureAwait(false);

        // The server's transcode has written its first segment by now.
        if (session is not null)
        {
            _sessions.Follow(session, start, "the server's transcode started");
        }

        return job;
    }

    /// <inheritdoc />
    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
