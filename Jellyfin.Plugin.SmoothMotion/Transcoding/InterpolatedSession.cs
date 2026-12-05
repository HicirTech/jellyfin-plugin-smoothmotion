using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SmoothMotion.Playback;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// One playback of interpolated video: the segments of the source as it is, which the server's transcode
/// and the plugin's passes make, the interpolated run that follows the player, and where the player was
/// last seen.
/// </summary>
/// <remarks>
/// Every transcode of the session gives a segment its name only once it is complete, so a segment's file
/// either does not exist or can be sent.
/// </remarks>
internal sealed class InterpolatedSession
{
    /// <summary>
    /// How far past a segment existing segments are looked for.
    /// </summary>
    public const int MaxLookahead = 600;

    // Checking for a finished segment costs a file lookup; a run takes most of a second per segment.
    private static readonly TimeSpan WaitInterval = TimeSpan.FromMilliseconds(20);

    // A failed or idle run is not started again sooner than this, except for a seek.
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(10);

    // A segment that no transcode could make is not tried again sooner than this. A player that waits for
    // one asks for it every ten seconds, and each try is a transcode that fails.
    private static readonly TimeSpan UnavailableFor = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly string _serverFolder;
    private readonly Dictionary<int, DateTime> _unavailable = [];
    private SegmentRun? _run;
    private (int Start, DateTime At)? _pending;
    private int _generation;
    private DateTime _lastRunStart = DateTime.MinValue;
    private SegmentRun? _pass;
    private int _serverStart;
    private int _serverNext;
    private int _released;
    private int? _lastRequested;
    private (int Segment, DateTime RequestedAt, DateTime? ServedAt)? _anchor;
    private DateTime _lastActivity = DateTime.UtcNow;

    /// <summary>
    /// Initializes a new instance of the <see cref="InterpolatedSession"/> class.
    /// </summary>
    /// <param name="id">The play session.</param>
    /// <param name="device">The device that plays it.</param>
    /// <param name="user">The user who plays it.</param>
    /// <param name="playlist">The server's playlist file.</param>
    /// <param name="setup">How the session is transcoded.</param>
    public InterpolatedSession(string id, string device, Guid user, string playlist, SessionSetup setup)
    {
        Id = id;
        Device = device;
        User = user;
        Playlist = playlist;
        Prefix = Path.GetFileNameWithoutExtension(playlist);
        _serverFolder = Path.GetDirectoryName(playlist) ?? string.Empty;
        Folder = _serverFolder + "/smoothmotion-" + Prefix;
        PassFolder = Folder + "/original";
        Setup = setup;
    }

    /// <summary>
    /// Gets the play session.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Gets the device that plays the session.
    /// </summary>
    public string Device { get; }

    /// <summary>
    /// Gets the user who plays the session.
    /// </summary>
    public Guid User { get; }

    /// <summary>
    /// Gets the server's playlist file, which names its segments.
    /// </summary>
    public string Playlist { get; }

    /// <summary>
    /// Gets the folder of the interpolated segments.
    /// </summary>
    public string Folder { get; }

    /// <summary>
    /// Gets the folder of the segments the plugin's passes make of the source as it is.
    /// </summary>
    public string PassFolder { get; }

    /// <summary>
    /// Gets the prefix of every segment's file name.
    /// </summary>
    public string Prefix { get; }

    /// <summary>
    /// Gets or sets how the session is transcoded, as the server's latest command has it.
    /// </summary>
    public SessionSetup Setup { get; set; }

    /// <summary>
    /// Gets the current interpolated run, or the one being started, or <c>null</c>.
    /// </summary>
    public RunState? Run
    {
        get
        {
            lock (_lock)
            {
                return _run?.State ?? (_pending is { } pending ? new RunState(pending.Start, pending.At, pending.Start, null, null, false) : null);
            }
        }
    }

    /// <summary>
    /// Gets the plugin's current pass over the source as it is, or <c>null</c>.
    /// </summary>
    public RunState? Pass
    {
        get
        {
            lock (_lock)
            {
                return _pass?.State;
            }
        }
    }

    /// <summary>
    /// Gets the segment the server's own transcode started at.
    /// </summary>
    public int ServerStart
    {
        get
        {
            lock (_lock)
            {
                return _serverStart;
            }
        }
    }

    /// <summary>
    /// Gets the first segment the server's own transcode has not finished.
    /// </summary>
    public int ServerNext
    {
        get
        {
            lock (_lock)
            {
                while (File.Exists(ServerPath(_serverNext)))
                {
                    _serverNext++;
                }

                return _serverNext;
            }
        }
    }

    /// <summary>
    /// Gets when the player last asked for a segment.
    /// </summary>
    public DateTime LastActivity
    {
        get
        {
            lock (_lock)
            {
                return _lastActivity;
            }
        }
    }

    /// <summary>
    /// Notes where the server's own transcode starts.
    /// </summary>
    /// <param name="segment">The segment.</param>
    public void ServerStartsAt(int segment)
    {
        lock (_lock)
        {
            _serverStart = segment;
            _serverNext = segment;
        }
    }

    /// <summary>
    /// Gets where the player was when it last seeked and got its first segment, if it has.
    /// </summary>
    /// <param name="requestedAfter">The time a newer report has to beat.</param>
    /// <returns>The point, or <c>null</c> while the seek's segment has not been served.</returns>
    public PlaybackPoint? SeekPoint(out DateTime requestedAfter)
    {
        lock (_lock)
        {
            requestedAfter = _anchor?.RequestedAt ?? DateTime.MinValue;
            return _anchor is { ServedAt: { } served } anchor
                ? SegmentPolicy.AfterSeek(Setup.Timing.StartOf(anchor.Segment), Setup.Timing.Length, served)
                : null;
        }
    }

    /// <summary>
    /// Gets the file of an interpolated segment.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <returns>The path.</returns>
    public string SegmentPath(int segment) => Folder + "/" + FileName(segment);

    /// <summary>
    /// Gets the file a pass of the plugin's writes a segment to.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <returns>The path.</returns>
    public string PassPath(int segment) => PassFolder + "/" + FileName(segment);

    /// <summary>
    /// Gets whether an interpolated segment is finished.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <returns><c>true</c> when it is.</returns>
    public bool HasSegment(int segment) => File.Exists(SegmentPath(segment));

    /// <summary>
    /// Finds a segment of the source as it is, from the server's transcode or a pass of the plugin's.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <returns>Its file, or <c>null</c> when nothing has made it yet.</returns>
    public string? FindOriginal(int segment)
    {
        var server = ServerPath(segment);
        if (File.Exists(server))
        {
            return server;
        }

        var pass = PassPath(segment);
        return File.Exists(pass) ? pass : null;
    }

    /// <summary>
    /// Gets the first segment from a given one on that is not interpolated.
    /// </summary>
    /// <param name="segment">The segment to look from.</param>
    /// <returns>The segment.</returns>
    public int FirstMissingFrom(int segment)
    {
        var missing = segment;
        while (missing - segment < MaxLookahead && HasSegment(missing))
        {
            missing++;
        }

        return missing;
    }

    /// <summary>
    /// Gets how many segments of the source as it is are missing from a given one on, up to a limit.
    /// </summary>
    /// <param name="segment">The first segment, which is missing.</param>
    /// <param name="limit">The most to count.</param>
    /// <returns>The number of segments up to the next one that exists.</returns>
    public int MissingOriginalsFrom(int segment, int limit)
    {
        var count = 1;
        while (count < limit && segment + count <= Setup.LastSegment && FindOriginal(segment + count) is null)
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// Gets whether the segments of the source as it is exist for a stretch.
    /// </summary>
    /// <param name="first">The first segment.</param>
    /// <param name="end">The segment after the last.</param>
    /// <returns><c>true</c> when all of them exist.</returns>
    public bool HasOriginals(int first, int end) => FirstMissingOriginal(first, end) is null;

    /// <summary>
    /// Notes a request and tells whether it is a seek rather than the segment after the last one.
    /// </summary>
    /// <param name="segment">The segment asked for.</param>
    /// <param name="now">The time.</param>
    /// <returns><c>true</c> for a seek.</returns>
    public bool Observe(int segment, DateTime now)
    {
        lock (_lock)
        {
            _lastActivity = now;
            var seek = _lastRequested is not { } last || (segment != last + 1 && segment != last);
            if (seek)
            {
                _anchor = (segment, now, null);
            }

            _lastRequested = segment;
            return seek;
        }
    }

    /// <summary>
    /// Notes that a segment went out, which starts playback after a seek.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <param name="now">The time.</param>
    public void Served(int segment, DateTime now)
    {
        lock (_lock)
        {
            if (_anchor is { ServedAt: null } anchor && anchor.Segment == segment)
            {
                _anchor = anchor with { ServedAt = now };
            }
        }
    }

    /// <summary>
    /// Notes that no transcode could make a segment: the source has nothing there, as past the end of a
    /// file that was cut short.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <param name="now">The time.</param>
    public void NoteUnavailable(int segment, DateTime now)
    {
        lock (_lock)
        {
            // A player that jumps about where the source has nothing leaves a note for each segment it
            // tried; the ones that no longer count go as the next one comes.
            foreach (var (noted, at) in _unavailable)
            {
                if (now - at >= UnavailableFor)
                {
                    _unavailable.Remove(noted);
                }
            }

            _unavailable[segment] = now;
        }
    }

    /// <summary>
    /// Gets whether no transcode could make a segment a short while ago.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <param name="now">The time.</param>
    /// <returns><c>true</c> while the segment is not worth another try.</returns>
    public bool IsUnavailable(int segment, DateTime now)
    {
        lock (_lock)
        {
            return _unavailable.TryGetValue(segment, out var at) && now - at < UnavailableFor;
        }
    }

    /// <summary>
    /// Gets whether the plugin's last pass started at a segment a short while ago and ended without it.
    /// </summary>
    /// <remarks>
    /// A pass that is stopped is taken from the session first, so one that is still here ended by itself:
    /// the source has nothing there for a transcode, and another pass would end the same way.
    /// </remarks>
    /// <param name="segment">The segment.</param>
    /// <param name="now">The time.</param>
    /// <returns><c>true</c> while another pass from the segment is not worth starting.</returns>
    public bool PassFoundNothingAt(int segment, DateTime now)
    {
        lock (_lock)
        {
            return _pass?.State is { Ended: true } pass && pass.Start == segment && pass.Next == segment && now - pass.StartedAt < UnavailableFor;
        }
    }

    /// <summary>
    /// Gets whether a run may start without a seek: not too soon after the last one started.
    /// </summary>
    /// <param name="now">The time.</param>
    /// <returns><c>true</c> when it may.</returns>
    public bool MayRetry(DateTime now)
    {
        lock (_lock)
        {
            return now - _lastRunStart >= RetryInterval;
        }
    }

    /// <summary>
    /// Detaches the current run and notes that a new one is starting.
    /// </summary>
    /// <param name="start">The segment the new run starts at.</param>
    /// <param name="now">The time.</param>
    /// <returns>The number of the new run, and the old run for the caller to stop.</returns>
    public (int Generation, SegmentRun? Old) BeginRun(int start, DateTime now)
    {
        lock (_lock)
        {
            var old = _run;
            _run = null;
            _pending = (start, now);
            _lastRunStart = now;
            return (++_generation, old);
        }
    }

    /// <summary>
    /// Gets whether a run that is starting is still the one wanted.
    /// </summary>
    /// <param name="generation">The number <see cref="BeginRun"/> gave.</param>
    /// <returns><c>false</c> once another run was begun or the run was ended.</returns>
    public bool IsCurrent(int generation)
    {
        lock (_lock)
        {
            return generation == _generation;
        }
    }

    /// <summary>
    /// Makes a started run the current one, unless a newer one was begun meanwhile.
    /// </summary>
    /// <param name="generation">The number <see cref="BeginRun"/> gave.</param>
    /// <param name="run">The run.</param>
    /// <returns><c>true</c> when it is current; otherwise the caller stops it.</returns>
    public bool CompleteRun(int generation, SegmentRun run)
    {
        lock (_lock)
        {
            if (generation != _generation)
            {
                return false;
            }

            _run = run;
            _pending = null;
            return true;
        }
    }

    /// <summary>
    /// Notes that a run could not start.
    /// </summary>
    /// <param name="generation">The number <see cref="BeginRun"/> gave.</param>
    public void FailRun(int generation)
    {
        lock (_lock)
        {
            if (generation == _generation)
            {
                _pending = null;
            }
        }
    }

    /// <summary>
    /// Detaches the current run, for the caller to stop.
    /// </summary>
    /// <returns>The run, if there was one.</returns>
    public SegmentRun? EndRun()
    {
        lock (_lock)
        {
            var run = _run;
            _run = null;
            _pending = null;
            _generation++;
            return run;
        }
    }

    /// <summary>
    /// Puts a pass in the place of the current one, for the caller to stop that.
    /// </summary>
    /// <param name="pass">The new pass, or <c>null</c> for none.</param>
    /// <returns>The pass it replaces, if there was one.</returns>
    public SegmentRun? ReplacePass(SegmentRun? pass)
    {
        lock (_lock)
        {
            var old = _pass;
            _pass = pass;
            return old;
        }
    }

    /// <summary>
    /// Lets go of a request that waits for its interpolated segment: the player has started to seek and
    /// wants this one answered so that it can ask for another.
    /// </summary>
    public void Release() => Interlocked.Increment(ref _released);

    /// <summary>
    /// Gets the first segment of the source as it is that is missing in a stretch.
    /// </summary>
    /// <param name="first">The first segment.</param>
    /// <param name="end">The segment after the last.</param>
    /// <returns>The segment, or <c>null</c> when all of them exist.</returns>
    public int? FirstMissingOriginal(int first, int end)
    {
        for (var segment = first; segment < end && segment <= Setup.LastSegment; segment++)
        {
            if (FindOriginal(segment) is null)
            {
                return segment;
            }
        }

        return null;
    }

    /// <summary>
    /// Waits until an interpolated segment is finished.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <param name="timeout">How long to wait at most.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> when it is finished in time and the player has not started to seek meanwhile.</returns>
    public async Task<bool> WaitForSegmentAsync(int segment, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var until = DateTime.UtcNow + timeout;
        var released = Volatile.Read(ref _released);
        while (!HasSegment(segment))
        {
            if (DateTime.UtcNow >= until || Volatile.Read(ref _released) != released || Run is not { Ended: false } run || run.Start > segment)
            {
                return false;
            }

            await Task.Delay(WaitInterval, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Deletes the interpolated segments from one on, and any a run left unfinished.
    /// </summary>
    /// <param name="segment">The first segment to delete.</param>
    public void DeleteFrom(int segment)
    {
        if (!Directory.Exists(Folder))
        {
            return;
        }

        var extension = Setup.Extension;
        foreach (var file in Directory.EnumerateFiles(Folder))
        {
            var name = Path.GetFileName(file);
            var unfinished = name.EndsWith(".tmp", StringComparison.Ordinal);
            if (unfinished
                || (name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(extension, StringComparison.Ordinal)
                    && int.TryParse(name.AsSpan(Prefix.Length, name.Length - Prefix.Length - extension.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    && index >= segment))
            {
                File.Delete(file);
            }
        }
    }

    private string FileName(int segment) => Prefix + segment.ToString(CultureInfo.InvariantCulture) + Setup.Extension;

    private string ServerPath(int segment) => _serverFolder + "/" + FileName(segment);
}
