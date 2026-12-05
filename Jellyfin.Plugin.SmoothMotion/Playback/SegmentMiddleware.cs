using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SmoothMotion.Transcoding;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Plugin.SmoothMotion.Playback;

/// <summary>
/// Answers the segment requests of interpolated sessions: with the interpolated segment where it is ready
/// in time, and with the segment of the source as it is otherwise.
/// </summary>
/// <remarks>
/// <para>
/// Left to the server, a seek past what it has transcoded stops its transcode and starts another at the
/// target, so the part it was working on is never finished and the next seek finds nothing either. Here
/// the server's transcode runs on to the end, a pass of the plugin's fills in where the player seeks ahead
/// of it, and a seek into anything made before is answered at once.
/// </para>
/// <para>
/// An interpolated run starts a few segments after a seek's target. From there each request waits for its
/// interpolated segment for as long as the player has video left to play, so that a slow or missing
/// worker costs smoothness and never a stall.
/// </para>
/// <para>
/// A session that plays is never answered with an error. Where nothing can make a segment, as past the
/// end of a file that was cut short, its request gets no answer.
/// </para>
/// </remarks>
internal sealed partial class SegmentMiddleware
{
    // Locks for that many sessions are a few kilobytes; past it the oldest are of no use anyway.
    private const int MaxSessions = 1000;

    // A playlist names its first segment within its first kilobytes.
    private const int PlaylistHeadBytes = 16 * 1024;

    // Says which track a segment came from, for tests and for looking into a playback.
    private const string TrackHeader = "X-SmoothMotion-Track";

    // The step in which the server moves a playing session's position on between the player's reports.
    private const int SessionStepSeconds = 1;

    private const int CopyBufferBytes = 64 * 1024;

    // A report that was on its way when the player seeked still tells the old position; one that
    // comes this long after the seek's request was sent after it. Sooner ones have to fit the seek.
    private static readonly TimeSpan ReportDelay = TimeSpan.FromSeconds(2);

    // How long a request for a segment that nothing can make is left without an answer. hls.js gives a
    // request up after ten seconds and asks again; this is for players that never do.
    private static readonly TimeSpan LeftOpen = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new(StringComparer.Ordinal);
    private readonly RequestDelegate _next;
    private readonly ITranscodeManager _transcodeManager;
    private readonly ISessionManager _sessionManager;
    private readonly IAuthService _authService;
    private readonly InterpolatedSessions _sessions;
    private readonly ILogger<SegmentMiddleware> _logger;

    public SegmentMiddleware(
        RequestDelegate next,
        ITranscodeManager transcodeManager,
        ISessionManager sessionManager,
        IAuthService authService,
        InterpolatedSessions sessions,
        ILogger<SegmentMiddleware> logger)
    {
        _next = next;
        _transcodeManager = transcodeManager;
        _sessionManager = sessionManager;
        _authService = authService;
        _sessions = sessions;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var query = context.Request.Query;
        var path = context.Request.Path.Value ?? string.Empty;
        if (!HttpMethods.IsGet(context.Request.Method)
            || !InterpolationRequest.IsRequested(float.TryParse(query["Framerate"], NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) ? rate : null)
            || query["PlaySessionId"].ToString() is not { Length: > 0 } sessionId)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (MainPlaylist().IsMatch(path))
        {
            EncodeAudio(context.Request);
            await ReadSegmentLengthAsync(context, sessionId).ConfigureAwait(false);
            return;
        }

        if (SegmentPath().Match(path) is not { Success: true } match)
        {
            if (MasterPlaylist().IsMatch(path))
            {
                EncodeAudio(context.Request);
            }

            await _next(context).ConfigureAwait(false);
            return;
        }

        EncodeAudio(context.Request);

        // One request at a time per session: a player's next request has to see what the last one started.
        if (_turns.Count >= MaxSessions)
        {
            _turns.Clear();
        }

        var turn = _turns.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        var segment = int.Parse(match.Groups["segment"].Value, CultureInfo.InvariantCulture);
        InterpolatedSession? session = null;
        string? moved = null;
        var unavailable = false;
        try
        {
            session = await FindAllowedAsync(context, sessionId).ConfigureAwait(false);
            if (session is null)
            {
                // The server answers what is not interpolated and a session's first request, which
                // starts its transcode.
                await _next(context).ConfigureAwait(false);
                return;
            }

            var now = DateTime.UtcNow;
            var seek = session.Observe(segment, now);
            unavailable = session.IsUnavailable(segment, now);
            if (!unavailable)
            {
                moved = MoveRun(session, segment, seek, now);
                var track = "interpolated";
                var empty = false;
                var file = await InterpolatedAsync(session, segment, seek, now, context.RequestAborted).ConfigureAwait(false);
                if (file is null)
                {
                    track = "original";
                    (file, empty) = await _sessions.GetOriginalAsync(
                        session,
                        segment,
                        () => _transcodeManager.GetTranscodingJob(sessionId),
                        context.RequestAborted).ConfigureAwait(false);
                }

                if (file is not null && await SendAsync(context, file, track).ConfigureAwait(false))
                {
                    session.Served(segment, DateTime.UtcNow);

                    // The server ends a transcode nobody asks it for; this one is meant to reach the end.
                    _transcodeManager.PingTranscodingJob(sessionId, null);
                    _sessions.KeepAhead(session, segment, _transcodeManager.GetTranscodingJob(sessionId));
                    return;
                }

                // The server answers what the plugin could not get made: it starts its transcode over at the
                // segment. Where a pass of the plugin's found nothing to transcode, the server's would not
                // start either, unless it seeks elsewhere; and one that did not start keeps the server from
                // starting another for the session, see InterpolatingTranscodeManager.
                if ((!empty || session.Setup.ServerSeeksBefore(segment)) && await AnswerFromServerAsync(context).ConfigureAwait(false))
                {
                    session.Served(segment, DateTime.UtcNow);
                    return;
                }

                unavailable = true;
                session.NoteUnavailable(segment, DateTime.UtcNow);
                _logger.LogInformation(
                    "Nothing could make segment {Segment} of {Path}; its request gets no answer, and the player goes on with what it has",
                    segment,
                    session.Setup.Plan.InputPath);
            }
        }
        finally
        {
            // The player has its segment, or has given up on it; either way the run goes where the player
            // is, unless nothing can be made there.
            if (session is not null && moved is not null && !unavailable)
            {
                _sessions.Follow(session, segment, moved);
            }

            turn.Release();
        }

        // Only a request for a segment that nothing can make gets here, after its session's turn: the
        // player's next request, for another part of the video, does not wait for this one.
        await LeaveOpenAsync(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the length of a playlist's segments in its text.
    /// </summary>
    /// <param name="playlist">The start of the server's playlist.</param>
    /// <returns>The length in ticks, or <c>null</c> when the playlist names no segment.</returns>
    internal static long? SegmentTicksOf(string playlist)
        => SegmentLength().Match(playlist) is { Success: true } match
            && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            ? ticks
            : null;

    /// <summary>
    /// Reads the part of a file a request asks for with a <c>Range</c> header.
    /// </summary>
    /// <param name="header">The header's value.</param>
    /// <param name="size">The size of the file.</param>
    /// <param name="start">The first byte asked for.</param>
    /// <param name="length">The number of bytes asked for.</param>
    /// <returns><c>true</c> for one range that lies in the file; otherwise the whole file is the answer.</returns>
    internal static bool TryReadRange(string? header, long size, out long start, out long length)
    {
        start = 0;
        length = size;
        if (ByteRange().Match(header ?? string.Empty) is not { Success: true } match)
        {
            return false;
        }

        var first = match.Groups["first"].Value;
        var last = match.Groups["last"].Value;
        if (first.Length == 0)
        {
            // The last so many bytes.
            if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var tail) || tail <= 0)
            {
                return false;
            }

            start = Math.Max(0, size - tail);
            length = size - start;
            return size > 0;
        }

        if (!long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start >= size)
        {
            start = 0;
            return false;
        }

        var end = last.Length > 0 && long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var named) ? Math.Min(named, size - 1) : size - 1;
        if (end < start)
        {
            start = 0;
            return false;
        }

        length = end - start + 1;
        return true;
    }

    // Has the server encode the audio of an interpolated playback instead of copying it: only then can
    // its transcodes fill what a source's audio lacks, see TrackCommand, and a damaged packet does not
    // reach the player's decoder. The playback's address does not say so, see PlaybackInfoMiddleware.
    private static void EncodeAudio(HttpRequest request)
    {
        var options = QueryHelpers.ParseQuery(request.QueryString.Value);
        options["AllowAudioStreamCopy"] = "false";
        request.QueryString = QueryString.Create(options);
    }

    // The server's playlist is where the exact length of a segment is written; the transcode that starts
    // with the first request has to know it.
    private async Task ReadSegmentLengthAsync(HttpContext context, string sessionId)
    {
        // Compressed, the playlist could not be read here.
        context.Request.Headers.AcceptEncoding = StringValues.Empty;
        var body = context.Response.Body;
        using var playlist = new MemoryStream();
        context.Response.Body = playlist;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = body;
        }

        if (context.Response.StatusCode == StatusCodes.Status200OK
            && SegmentTicksOf(Encoding.UTF8.GetString(playlist.GetBuffer(), 0, (int)Math.Min(playlist.Length, PlaylistHeadBytes))) is { } ticks)
        {
            _sessions.RecordSegmentLength(sessionId, ticks);
        }

        playlist.Position = 0;
        await playlist.CopyToAsync(body, context.RequestAborted).ConfigureAwait(false);
    }

    // Has the server answer a playing session's request, and passes its answer on unless it is an error.
    // The answer is kept back to be looked at first; a segment is a megabyte or two.
    private async Task<bool> AnswerFromServerAsync(HttpContext context)
    {
        var body = context.Response.Body;
        using var answer = new MemoryStream();
        context.Response.Body = answer;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = body;
        }

        if (context.Response.StatusCode >= StatusCodes.Status400BadRequest)
        {
            return false;
        }

        answer.Position = 0;
        await answer.CopyToAsync(body, context.RequestAborted).ConfigureAwait(false);
        return true;
    }

    // The web client ends a playback that has started at the first segment request that is answered with
    // an error: for good, without a message or another try, and also when the segment is for half a minute
    // ahead of what plays. Past the end of a file that was cut short no transcode has anything to make, and
    // the server's answer is an error. A request without an answer only makes the player wait, once it has
    // played what it has, as it does with the file itself; a seek back plays on.
    private static async Task LeaveOpenAsync(HttpContext context)
    {
        try
        {
            await Task.Delay(LeftOpen, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The player has given the request up.
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    }

    // Gets the interpolated segment when it is there or comes in time.
    private async Task<string?> InterpolatedAsync(InterpolatedSession session, int segment, bool seek, DateTime now, CancellationToken cancellationToken)
    {
        if (session.HasSegment(segment))
        {
            return session.SegmentPath(segment);
        }

        var timing = session.Setup.Timing;
        var due = seek ? now : SegmentPolicy.DueAt(timing.StartOf(segment), PlayerPoint(session, segment, now));
        var readyAt = session.Run?.EstimateReadyAt(segment, SegmentPolicy.ExpectedSpeed / (double)timing.Length, _sessions.FirstSegmentTime);
        var hold = SegmentPolicy.Hold(now, due, readyAt);
        if (hold > TimeSpan.Zero && await session.WaitForSegmentAsync(segment, hold, cancellationToken).ConfigureAwait(false))
        {
            return session.SegmentPath(segment);
        }

        _logger.LogDebug(
            "Segment {Segment} is not interpolated: the player needs it in {Due:0.0} s, the run has it in {Ready:0.0} s, waited {Hold:0.0} s for it ({Run})",
            segment,
            (due - now).TotalSeconds,
            readyAt is { } ready ? (ready - now).TotalSeconds : double.NaN,
            hold.TotalSeconds,
            session.Run);
        return null;
    }

    // The middleware runs before the server's authentication, so it asks for it itself. A request it
    // does not know goes to the server, which turns it away.
    private async Task<InterpolatedSession?> FindAllowedAsync(HttpContext context, string sessionId)
    {
        if (_sessions.Find(sessionId) is not { } session)
        {
            return null;
        }

        try
        {
            var authorization = await _authService.Authenticate(context.Request).ConfigureAwait(false);
            return authorization.IsAuthenticated && (session.User.Equals(default) || authorization.UserId.Equals(session.User)) ? session : null;
        }
        catch (SecurityException)
        {
            return null;
        }
    }

    // Stops the run when the player needs one elsewhere: after a seek, when its run has ended, or when it
    // has got far ahead of it. The new run starts once this request is answered, so that the transcode
    // that makes the player's next segments has the machine to itself until then. Returns why, or null.
    private string? MoveRun(InterpolatedSession session, int segment, bool seek, DateTime now)
    {
        string reason;
        if (seek)
        {
            reason = "the player seeked";
        }
        else if (session.HasSegment(segment) || !session.MayRetry(now))
        {
            return null;
        }
        else if (session.Run is not { Ended: false } run)
        {
            reason = "no run was making its segments";
        }
        else if (SegmentPolicy.IsLeftBehind(run, segment))
        {
            reason = "the player got far ahead";
        }
        else
        {
            return null;
        }

        if (_sessions.RunStartFor(session, segment) is null)
        {
            return null;
        }

        _sessions.Stop(session);
        return reason;
    }

    // Where the player is: where the server has its session, once the player has reported since its last
    // seek, or else playing on from the segment the seek got.
    private PlaybackPoint PlayerPoint(InterpolatedSession session, int segment, DateTime now)
    {
        var seeked = session.SeekPoint(out var seekedAt);
        var player = _sessionManager.Sessions.FirstOrDefault(player => string.Equals(player.DeviceId, session.Device, StringComparison.Ordinal));
        if (player is { PlayState.PositionTicks: { } ticks } && player.LastPlaybackCheckIn > seekedAt)
        {
            // Between a player's reports the server moves the session's position on by itself, a second
            // at a time, so it is current, and the player up to a second further.
            var position = ((decimal)ticks / TimeSpan.TicksPerSecond) + SessionStepSeconds;
            if (player.LastPlaybackCheckIn > seekedAt + ReportDelay
                || (seeked is { } point && SegmentPolicy.FitsSeek(position, point, session.Setup.Timing.Length, now)))
            {
                return new PlaybackPoint(now, position, player.PlayState.IsPaused);
            }
        }

        // Before the seek's own segment has gone out the player has nothing to play.
        return seeked ?? new PlaybackPoint(now, session.Setup.Timing.StartOf(segment), false);
    }

    // Sends a finished segment, or the part of it the request asks for.
    private static async Task<bool> SendAsync(HttpContext context, string path, string track)
    {
        FileStream file;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (IOException)
        {
            // A new run has just deleted it.
            return false;
        }

        await using (file.ConfigureAwait(false))
        {
            var response = context.Response;
            if (TryReadRange(context.Request.Headers.Range, file.Length, out var start, out var length))
            {
                response.StatusCode = StatusCodes.Status206PartialContent;
                response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture, $"bytes {start}-{start + length - 1}/{file.Length}");
            }

            response.ContentType = path.EndsWith(".ts", StringComparison.Ordinal) ? "video/mp2t" : "video/mp4";
            response.ContentLength = length;
            response.Headers.AcceptRanges = "bytes";
            response.Headers[TrackHeader] = track;
            file.Seek(start, SeekOrigin.Begin);
            await StreamCopyOperation.CopyToAsync(file, response.Body, length, CopyBufferBytes, context.RequestAborted).ConfigureAwait(false);
        }

        return true;
    }

    [GeneratedRegex(@"/videos/[0-9a-f-]{32,36}/hls1/[^/]+/(?<segment>\d+)\.(?<extension>[a-z0-9]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex SegmentPath();

    [GeneratedRegex(@"/videos/[0-9a-f-]{32,36}/main\.m3u8$", RegexOptions.IgnoreCase)]
    private static partial Regex MainPlaylist();

    [GeneratedRegex(@"/videos/[0-9a-f-]{32,36}/master\.m3u8$", RegexOptions.IgnoreCase)]
    private static partial Regex MasterPlaylist();

    [GeneratedRegex(@"actualSegmentLengthTicks=([1-9]\d*)", RegexOptions.IgnoreCase)]
    private static partial Regex SegmentLength();

    [GeneratedRegex(@"^bytes=(?<first>\d*)-(?<last>\d*)$")]
    private static partial Regex ByteRange();
}
