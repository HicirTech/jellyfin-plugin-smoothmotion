using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SmoothMotion.Playback;
using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// The interpolated sessions being played, and the transcodes the plugin runs for them.
/// </summary>
/// <remarks>
/// An interpolated session has two tracks of the same segments.
/// <para>
/// One is the source as it is. The server transcodes it as it would any other, many times faster than
/// playback and from the start to the end; where a player seeks past what that has reached, a pass of the
/// plugin's transcodes two minutes from there. Nothing made is thrown away, so the track fills up and a
/// seek finds its segments at once.
/// </para>
/// <para>
/// The other is interpolated: a run of the server's ffmpeg takes its video from the worker and writes the
/// segments a little faster than playback, starting a few segments after where the player is.
/// </para>
/// The player gets the interpolated segment where it is there in time, and the other one otherwise.
/// </remarks>
internal sealed class InterpolatedSessions : ISeekNotices, IDisposable
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    // A player that asks for nothing this long is paused or gone. Its run stops, and starts again when it
    // is back; after the longer time its interpolated segments are deleted.
    private static readonly TimeSpan IdleRun = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IdleSession = TimeSpan.FromMinutes(10);

    // Measured on the 780M: the worker's pipeline and the server's ffmpeg start, and a segment's worth of
    // interpolated video goes through both.
    private static readonly TimeSpan InitialFirstSegment = TimeSpan.FromSeconds(2.5);

    // A transcode of the source as it is finishes a segment every 80 ms.
    private static readonly TimeSpan OriginalPoll = TimeSpan.FromMilliseconds(10);

    // A pass has its first segment within a second; one that has none after this long has failed.
    private static readonly TimeSpan OriginalTimeout = TimeSpan.FromSeconds(10);

    // How long a run waits for the segments the player needs before it: a pass makes them in half a second.
    private static readonly TimeSpan OriginalsFirst = TimeSpan.FromSeconds(2);

    // How long, and how often, a run asks the worker again for the slot its predecessor is giving up.
    private static readonly TimeSpan SlotWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SlotRetry = TimeSpan.FromMilliseconds(150);

    // The longest the server's transcode is paused for a pass, whatever becomes of the pass.
    private static readonly TimeSpan HoldBackLimit = TimeSpan.FromSeconds(4);

    private readonly ConcurrentDictionary<string, InterpolatedSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _segmentTicks = new(StringComparer.Ordinal);
    private readonly WorkerClient _worker;
    private readonly SourceRegistry _sources;
    private readonly SourceProbe _probe;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IServerApplicationPaths _paths;
    private readonly ILogger<InterpolatedSessions> _logger;
    private readonly Timer _sweep;
    private long _firstSegmentTicks = InitialFirstSegment.Ticks;

    /// <summary>
    /// Initializes a new instance of the <see cref="InterpolatedSessions"/> class.
    /// </summary>
    /// <param name="worker">The worker client.</param>
    /// <param name="sources">The sources the worker may download.</param>
    /// <param name="probe">The source timing probe.</param>
    /// <param name="mediaEncoder">The server's media encoder, which knows where ffmpeg is.</param>
    /// <param name="paths">The server's paths, for the runs' logs.</param>
    /// <param name="logger">The logger.</param>
    public InterpolatedSessions(
        WorkerClient worker,
        SourceRegistry sources,
        SourceProbe probe,
        IMediaEncoder mediaEncoder,
        IServerApplicationPaths paths,
        ILogger<InterpolatedSessions> logger)
    {
        _worker = worker;
        _sources = sources;
        _probe = probe;
        _mediaEncoder = mediaEncoder;
        _paths = paths;
        _logger = logger;
        _sweep = new Timer(_ => Sweep(), null, SweepInterval, SweepInterval);
    }

    /// <summary>
    /// Gets how long a run takes to finish its first segment, as recent runs did.
    /// </summary>
    public TimeSpan FirstSegmentTime => TimeSpan.FromTicks(Interlocked.Read(ref _firstSegmentTicks));

    /// <summary>
    /// Gets an interpolated session.
    /// </summary>
    /// <param name="id">The play session.</param>
    /// <returns>The session, or <c>null</c> when the session is not interpolated.</returns>
    public InterpolatedSession? Find(string id) => _sessions.TryGetValue(id, out var session) ? session : null;

    /// <summary>
    /// Notes the length of a session's segments, as its playlist has it.
    /// </summary>
    /// <param name="id">The play session.</param>
    /// <param name="ticks">The length in ticks.</param>
    public void RecordSegmentLength(string id, long ticks) => _segmentTicks[id] = ticks;

    /// <summary>
    /// Sets up the interpolation of a transcode the server is about to start, and gets the command the
    /// server runs for its own track.
    /// </summary>
    /// <remarks>
    /// The interpolated run starts once the server's transcode has, see <see cref="Follow"/>.
    /// </remarks>
    /// <param name="state">The stream state the server built the command from.</param>
    /// <param name="playlist">The playlist the transcode writes.</param>
    /// <param name="commandLine">The server's command.</param>
    /// <param name="user">The user who plays it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The command line for the server's transcode and, when it is interpolated, its session and first segment.</returns>
    public async Task<(string CommandLine, InterpolatedSession? Session, int Start)> PrepareAsync(
        StreamState state,
        string playlist,
        string commandLine,
        Guid user,
        CancellationToken cancellationToken)
    {
        var path = state.MediaPath;
        var command = FfmpegCommand.Parse(commandLine);
        if (WorkerSettings.Current is null)
        {
            _logger.LogInformation("Not interpolating {Path}: no worker is configured", path);
            return (commandLine, null, 0);
        }

        if (state.Request.PlaySessionId is not { Length: > 0 } id)
        {
            _logger.LogInformation("Not interpolating {Path}: the request names no play session", path);
            return (commandLine, null, 0);
        }

        if (command.ValueOf("-hls_playlist_type") != "vod")
        {
            _logger.LogInformation("Not interpolating {Path}: the stream has no fixed length", path);
            return (commandLine, null, 0);
        }

        // A browser discards an fMP4 segment whose audio does not meet the segment before it to the frame,
        // which segments of two tracks only do by chance; see PlaybackInfoMiddleware, which asks for MPEG-TS.
        if (command.ValueOf("-hls_segment_type") is { } segments && segments != "mpegts")
        {
            _logger.LogInformation("Not interpolating {Path}: its segments are not MPEG-TS", path);
            return (commandLine, null, 0);
        }

        if (!InterpolationPlan.TryCreate(state, command, out var plan, out var reason))
        {
            _logger.LogInformation("Not interpolating {Path}: {Reason}", path, reason);
            return (commandLine, null, 0);
        }

        var start = TrackCommand.StartNumber(command);
        if (SegmentTicks(id, command, start) is not { } ticks)
        {
            ticks = state.SegmentLength * TimeSpan.TicksPerSecond;
            _logger.LogWarning("The playlist of {Path} was not seen; its segments may not meet the interpolated ones", path);
        }

        var source = await _probe.GetAsync(plan.InputPath, plan.VideoIndex, cancellationToken).ConfigureAwait(false);
        var timing = new SegmentTiming(ticks, source?.Timing);
        var runtime = state.RunTimeTicks is > 0 ? state.RunTimeTicks : null;
        var lastSegment = runtime is { } length ? (int)((length - 1) / ticks) : int.MaxValue;
        var seconds = (decimal?)runtime / TimeSpan.TicksPerSecond;
        var setup = new SessionSetup(plan, commandLine, timing, lastSegment, seconds, Path.GetExtension(command.ValueOf("-hls_segment_filename")) ?? ".ts", source?.PixelAspectAt(plan.Width, plan.Height));
        var device = state.BaseRequest.DeviceId ?? id;
        var session = _sessions.AddOrUpdate(
            id,
            _ => new InterpolatedSession(id, device, user, playlist, setup),
            (_, existing) =>
            {
                existing.Setup = setup;
                return existing;
            });
        session.ServerStartsAt(start);

        _logger.LogInformation(
            "Interpolating {Path} for {Device} at {Width}x{Height} from {SourceRate} to {TargetRate} fps; the server's transcode starts at segment {Segment}",
            path,
            device,
            plan.Width,
            plan.Height,
            plan.SourceRate,
            plan.TargetRate,
            start);
        return (TrackCommand.ForServer(setup), session, start);
    }

    /// <summary>
    /// Gets where a run for a player at a segment would start, unless the current run gets there about as soon.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="segment">The segment the player is at.</param>
    /// <returns>The segment to start a run at, or <c>null</c> when none is needed.</returns>
    public int? RunStartFor(InterpolatedSession session, int segment)
    {
        var setup = session.Setup;
        var lead = SegmentPolicy.Lead(FirstSegmentTime, setup.Timing.Length);
        var missing = session.FirstMissingFrom(segment);
        var start = SegmentPolicy.RunStart(segment, missing, lead);
        return start > setup.LastSegment || missing - segment >= InterpolatedSession.MaxLookahead || SegmentPolicy.Covers(session.Run, start, lead)
            ? null
            : start;
    }

    /// <summary>
    /// Starts a run for a player at a segment, in place of the current one, unless that gets there about as soon.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="segment">The segment the player is at.</param>
    /// <param name="reason">Why, for the log.</param>
    public void Follow(InterpolatedSession session, int segment, string reason)
    {
        if (RunStartFor(session, segment) is not { } start)
        {
            return;
        }

        var (generation, old) = session.BeginRun(start, DateTime.UtcNow);
        old?.Dispose();
        _ = StartRunAsync(session, generation, segment, start, reason);
    }

    /// <summary>
    /// Gets a segment of the source as it is: one that exists, one that a running transcode is about to
    /// finish, or else one from a pass started for it.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="segment">The segment.</param>
    /// <param name="server">Gets the server's own transcode of the session, if it has one.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The segment's file, or <c>null</c> when the plugin could not get it made, and then whether a pass
    /// that started at the segment ended without it: the source has nothing there for a transcode.
    /// </returns>
    public async Task<(string? Path, bool Empty)> GetOriginalAsync(InterpolatedSession session, int segment, Func<TranscodingJob?> server, CancellationToken cancellationToken)
    {
        var until = DateTime.UtcNow + OriginalTimeout;
        var started = false;
        while (true)
        {
            if (session.FindOriginal(segment) is { } path)
            {
                return (path, false);
            }

            var job = server();
            var comes = SegmentPolicy.ComesSoon(segment, session.ServerStart, session.ServerNext, job is { HasExited: false })
                || (session.Pass is { } pass && SegmentPolicy.ComesSoon(segment, pass.Start, pass.Next, !pass.Ended));
            if (!comes)
            {
                // A pass that ended without the segment has failed, and so would another.
                var empty = session.PassFoundNothingAt(segment, DateTime.UtcNow);
                if (started || empty || !StartPass(session, segment, job))
                {
                    var made = session.FindOriginal(segment);
                    return (made, empty && made is null);
                }

                started = true;
            }

            if (DateTime.UtcNow >= until)
            {
                return (null, false);
            }

            await Task.Delay(OriginalPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void PlayerSeeks(string playSessionId) => Find(playSessionId)?.Release();

    /// <summary>
    /// Keeps the source as it is transcoded a little past what a player has, so that a segment of it is
    /// there whenever the interpolated one is not: the interpolated run may be all that got that far.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="segment">The segment the player just got.</param>
    /// <param name="server">The server's own transcode of the session, if it has one.</param>
    public void KeepAhead(InterpolatedSession session, int segment, TranscodingJob? server)
    {
        var now = DateTime.UtcNow;
        if (session.FirstMissingOriginal(segment + 1, segment + 1 + SegmentPolicy.Ahead) is not { } missing
            || session.IsUnavailable(missing, now)
            || session.PassFoundNothingAt(missing, now)
            || SegmentPolicy.ComesSoon(missing, session.ServerStart, session.ServerNext, server is { HasExited: false })
            || (session.Pass is { Ended: false } pass && missing >= pass.Start))
        {
            return;
        }

        StartPass(session, missing, server);
    }

    /// <summary>
    /// Stops a session's run, which leaves the machine to the transcodes of the source as it is.
    /// </summary>
    /// <param name="session">The session.</param>
    public void Stop(InterpolatedSession session) => session.EndRun()?.Dispose();

    /// <summary>
    /// Ends a session whose transcode the server could not start, which leaves its requests to the server.
    /// </summary>
    /// <param name="session">The session.</param>
    public void GiveUp(InterpolatedSession session) => End(session, "the server's transcode did not start");

    /// <summary>
    /// Ends the sessions whose files the server deletes as it stops their transcodes.
    /// </summary>
    /// <param name="deviceId">The device whose transcodes stop.</param>
    /// <param name="playSessionId">The play session, or <c>null</c> for all of the device's.</param>
    /// <param name="deleteFiles">Tells, for a playlist, whether the server deletes its files.</param>
    public void OnServerStopped(string deviceId, string? playSessionId, Func<string, bool> deleteFiles)
    {
        foreach (var session in _sessions.Values)
        {
            if (session.Device == deviceId && (playSessionId is null || session.Id == playSessionId) && deleteFiles(session.Playlist))
            {
                End(session, "playback stopped");
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _sweep.Dispose();
        foreach (var session in _sessions.Values)
        {
            End(session, "the server stops");
        }
    }

    // The playlist's segment length, or, for a transcode that starts later, its seek position per segment.
    private long? SegmentTicks(string id, FfmpegCommand command, int start)
    {
        if (_segmentTicks.TryGetValue(id, out var ticks))
        {
            return ticks;
        }

        if (start > 0 && command.ValueOf("-ss") is { } seek && TimeSpan.TryParse(seek, CultureInfo.InvariantCulture, out var position))
        {
            return (long)Math.Round(position.TotalMilliseconds / start) * TimeSpan.TicksPerMillisecond;
        }

        return null;
    }

    // Transcodes the source as it is from a segment the player asked for and nothing has made, as far
    // as the next segment that exists and for two minutes at most.
    private bool StartPass(InterpolatedSession session, int segment, TranscodingJob? server)
    {
        var setup = session.Setup;
        if (segment > setup.LastSegment)
        {
            return false;
        }

        try
        {
            session.ReplacePass(null)?.Dispose();
            Directory.CreateDirectory(session.PassFolder);
            var count = session.MissingOriginalsFrom(segment, SegmentPolicy.PassSegments);
            var pass = SegmentRun.Launch(
                _mediaEncoder.EncoderPath,
                TrackCommand.ForPass(setup, segment, count, session.PassFolder),
                segment,
                session.PassPath,
                LogPath(session, segment, "original"),
                _ => { },
                state => _logger.LogDebug("The pass over {Path} from segment {Segment} ended after {Count} segments", setup.Plan.InputPath, state.Start, state.Next - state.Start));
            session.ReplacePass(pass)?.Dispose();
            if (server is { HasExited: false, Process: { } process })
            {
                _ = HoldBackAsync(process, pass);
            }

            _logger.LogInformation(
                "Transcoding {Path} as it is for {Device} from segment {Segment}, {Count} segments: the server's transcode has not been there",
                setup.Plan.InputPath,
                session.Device,
                segment,
                count);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            _logger.LogWarning(ex, "Could not transcode {Path} from segment {Segment}; the server does it", setup.Plan.InputPath, segment);
            return false;
        }
    }

    // Pauses the server's transcode, which works its way through the whole video, while a pass makes
    // the segments a player is waiting for: sharing the encoder, the pass took twice as long.
    private static async Task HoldBackAsync(System.Diagnostics.Process server, SegmentRun pass)
    {
        if (!ProcessSignal.Pause(server))
        {
            return;
        }

        try
        {
            var limit = DateTime.UtcNow + HoldBackLimit;
            while (DateTime.UtcNow < limit && !pass.State.Ended)
            {
                await Task.Delay(OriginalPoll).ConfigureAwait(false);
            }
        }
        finally
        {
            ProcessSignal.Resume(server);
        }
    }

    private string LogPath(InterpolatedSession session, int segment, string track)
        => Path.Combine(
            _paths.LogDirectoryPath,
            string.Create(CultureInfo.InvariantCulture, $"FFmpeg.SmoothMotion-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{session.Id}_{segment}_{track}.log"));

    private async Task StartRunAsync(InterpolatedSession session, int generation, int player, int start, string reason)
    {
        var setup = session.Setup;
        var begun = DateTime.UtcNow;
        string? token = null;
        try
        {
            if (WorkerSettings.Current is not { } worker)
            {
                session.FailRun(generation);
                return;
            }

            // The segments the player needs first come first: started beside the transcode that makes
            // them, a run takes the machine from it and the player waits.
            var until = DateTime.UtcNow + OriginalsFirst;
            while (!session.HasOriginals(player, start) && DateTime.UtcNow < until && session.IsCurrent(generation))
            {
                await Task.Delay(OriginalPoll).ConfigureAwait(false);
            }

            if (!session.IsCurrent(generation))
            {
                return;
            }

            session.DeleteFrom(start);
            Directory.CreateDirectory(session.Folder);
            token = _sources.Add(setup.Plan.InputPath);
            var seek = setup.Timing.SeekTo(start);
            var job = (setup.Plan with { Seek = seek }).ToJob(new Uri(worker.Server, "SmoothMotion/Source/" + token), session.Device);
            var stream = await RegisterAsync(worker, job, session, generation).ConfigureAwait(false);
            var commandLine = TrackCommand.ForInterpolation(setup, start, session.Folder, stream);
            var released = token;

            // What a request waits for is counted from when the run was wanted, not from when its process started.
            var sinceBegun = DateTime.UtcNow - begun;
            var run = SegmentRun.Launch(
                _mediaEncoder.EncoderPath,
                commandLine,
                start,
                session.SegmentPath,
                LogPath(session, start, "interpolated"),
                took => OnFirstSegment(took + sinceBegun),
                state => OnRunEnded(setup, state, released));
            token = null;
            if (!session.CompleteRun(generation, run))
            {
                run.Dispose();
                return;
            }

            _logger.LogInformation(
                "Interpolating {Path} for {Device} from segment {Segment}, {Position} s: {Reason}",
                setup.Plan.InputPath,
                session.Device,
                start,
                setup.Timing.StartOf(start),
                reason);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            session.FailRun(generation);
            _logger.LogInformation("Not interpolating {Path} for {Device} yet: the worker has no free slot", setup.Plan.InputPath, session.Device);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            session.FailRun(generation);
            _logger.LogWarning(ex, "Could not interpolate {Path} from segment {Segment}; the server's transcode plays on", setup.Plan.InputPath, start);
        }
        finally
        {
            if (token is not null)
            {
                _sources.Remove(token);
            }
        }
    }

    // Registers a run's job with the worker. The run before it was stopped a moment ago, and the worker
    // has no free slot until it has stopped that one's pipeline, so being turned away is worth another try.
    private async Task<Uri> RegisterAsync(WorkerSettings worker, InterpolationJob job, InterpolatedSession session, int generation)
    {
        var until = DateTime.UtcNow + SlotWait;
        while (true)
        {
            try
            {
                return await _worker.RegisterAsync(worker, job, CancellationToken.None).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable && DateTime.UtcNow < until && session.IsCurrent(generation))
            {
                await Task.Delay(SlotRetry).ConfigureAwait(false);
            }
        }
    }

    // Moves the estimate halfway to what the latest run took.
    private void OnFirstSegment(TimeSpan took)
    {
        _logger.LogDebug("An interpolated run finished its first segment after {Seconds:0.00} s", took.TotalSeconds);
        var estimate = Interlocked.Read(ref _firstSegmentTicks);
        Interlocked.Exchange(ref _firstSegmentTicks, (estimate + took.Ticks) / 2);
    }

    private void OnRunEnded(SessionSetup setup, RunState state, string token)
    {
        _sources.Remove(token);
        var made = state.Next - state.Start;
        var speed = made > 1 && state.LastAt > state.FirstAt
            ? (double)((made - 1) * setup.Timing.Length) / (state.LastAt - state.FirstAt).Value.TotalSeconds
            : 0;
        _logger.LogInformation(
            "Stopped interpolating {Path} from segment {Segment} after {Count} segments at {Speed:0.00} times real time",
            setup.Plan.InputPath,
            state.Start,
            made,
            speed);
    }

    private void End(InterpolatedSession session, string reason)
    {
        if (!_sessions.TryRemove(session.Id, out _))
        {
            return;
        }

        _segmentTicks.TryRemove(session.Id, out _);
        session.EndRun()?.Dispose();
        session.ReplacePass(null)?.Dispose();
        try
        {
            Directory.Delete(session.Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Already gone, or the server's own cleanup takes it.
        }

        _logger.LogDebug("Ended the interpolated session {Session}: {Reason}", session.Id, reason);
    }

    private void Sweep()
    {
        var now = DateTime.UtcNow;
        foreach (var session in _sessions.Values)
        {
            var idle = now - session.LastActivity;
            try
            {
                if (idle > IdleSession)
                {
                    End(session, "idle");
                }
                else if (idle > IdleRun)
                {
                    session.ReplacePass(null)?.Dispose();
                    if (session.EndRun() is { } run)
                    {
                        run.Dispose();
                        _logger.LogInformation("Stopped interpolating for {Device} while its player asks for nothing", session.Device);
                    }
                }
            }
            catch (Exception ex)
            {
                // A timer that throws takes the server down.
                _logger.LogError(ex, "Could not clean up the interpolated session {Session}", session.Id);
            }
        }
    }
}
