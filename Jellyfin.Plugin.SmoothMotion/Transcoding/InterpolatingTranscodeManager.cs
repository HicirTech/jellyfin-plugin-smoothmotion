using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common;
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
/// interpolated starts as the server built it, and one that does not start a playback is noted, so that
/// its video plays without the plugin from then on.
/// </remarks>
internal sealed class InterpolatingTranscodeManager : ITranscodeManager, IDisposable
{
    private readonly ITranscodeManager _inner;
    private readonly InterpolatedSessions _sessions;
    private readonly StartFailures _failures;
    private readonly ILogger<InterpolatingTranscodeManager> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="InterpolatingTranscodeManager"/> class.
    /// </summary>
    /// <param name="inner">The server's transcode manager.</param>
    /// <param name="sessions">The interpolated sessions.</param>
    /// <param name="failures">The videos whose transcode did not start.</param>
    /// <param name="logger">The logger.</param>
    public InterpolatingTranscodeManager(
        ITranscodeManager inner,
        InterpolatedSessions sessions,
        StartFailures failures,
        ILogger<InterpolatingTranscodeManager> logger)
    {
        _inner = inner;
        _sessions = sessions;
        _failures = failures;
        _logger = logger;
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

        // A session that is known here has started, and the server starts its transcode over for it.
        var playing = state.Request.PlaySessionId is { Length: > 0 } id && _sessions.Find(id) is not null;
        var (arguments, session, start) = await _sessions.PrepareAsync(state, outputPath, commandLineArguments, userId, cancellationTokenSource.Token)
            .ConfigureAwait(false);
        TranscodingJob job;
        try
        {
            job = await _inner.StartFfMpeg(state, outputPath, arguments, userId, transcodingJobType, cancellationTokenSource, workingDirectory)
                .ConfigureAwait(false);
        }
        catch (FfmpegException) when (playing)
        {
            // In a session that plays, a transcode that does not start says nothing of the video: the
            // source has nothing where it was to start, and the session's other segments still play.
            // The server keeps such a transcode as the session's, with the request that started it counted
            // as one it still answers, and has every later start for the session wait for that request.
            // Stopping it, as the server does itself before it starts another, takes it out of the way.
            await _inner.KillTranscodingJobs(state.BaseRequest.DeviceId ?? string.Empty, state.Request.PlaySessionId, _ => false).ConfigureAwait(false);
            throw;
        }
        catch (FfmpegException)
        {
            // The server's ffmpeg ended before its first segment. This playback rules out playing the file
            // itself, so without a note of it a video that plays without the plugin would not play with it.
            _failures.Add(state.BaseRequest.Id, DateTime.UtcNow);
            if (session is not null)
            {
                _sessions.GiveUp(session);
            }

            _logger.LogWarning("The transcode of {Path} did not start; the video plays without interpolation for now", state.MediaPath);
            throw;
        }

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
