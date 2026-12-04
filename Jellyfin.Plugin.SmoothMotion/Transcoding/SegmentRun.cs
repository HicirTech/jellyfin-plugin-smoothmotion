using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// One ffmpeg process that writes a session's segments from a given segment on, for either of its tracks.
/// </summary>
internal sealed class SegmentRun : IDisposable
{
    // How often the folder is checked for finished segments; a segment takes most of a second to make.
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    // A killed process is gone within milliseconds.
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private readonly Process _process;
    private readonly Func<int, string> _segmentPath;
    private readonly StreamWriter _log;
    private int _next;
    private DateTime? _firstAt;
    private DateTime? _lastAt;
    private bool _ended;
    private bool _logClosed;
    private bool _disposed;

    private SegmentRun(int start, ProcessStartInfo startInfo, Func<int, string> segmentPath, string logPath)
    {
        Start = start;
        StartedAt = DateTime.UtcNow;
        _next = start;
        _segmentPath = segmentPath;
        _log = new StreamWriter(logPath);
        _process = new Process { StartInfo = startInfo };
        _process.ErrorDataReceived += OnErrorOutput;
    }

    /// <summary>
    /// Gets the segment the run started at.
    /// </summary>
    public int Start { get; }

    /// <summary>
    /// Gets when the run started.
    /// </summary>
    public DateTime StartedAt { get; }

    /// <summary>
    /// Gets what the run has made so far.
    /// </summary>
    public RunState State
    {
        get
        {
            lock (_lock)
            {
                return new RunState(Start, StartedAt, _next, _firstAt, _lastAt, _ended);
            }
        }
    }

    /// <summary>
    /// Starts a run.
    /// </summary>
    /// <param name="encoderPath">The server's ffmpeg.</param>
    /// <param name="commandLine">The run's command line.</param>
    /// <param name="start">The segment the command starts at.</param>
    /// <param name="segmentPath">Where the run writes a segment.</param>
    /// <param name="logPath">The file that keeps ffmpeg's output.</param>
    /// <param name="firstSegment">Called with the time the first segment took.</param>
    /// <param name="ended">Called once the process has ended, with what it made.</param>
    /// <returns>The run.</returns>
    public static SegmentRun Launch(
        string encoderPath,
        string commandLine,
        int start,
        Func<int, string> segmentPath,
        string logPath,
        Action<TimeSpan> firstSegment,
        Action<RunState> ended)
    {
        var startInfo = new ProcessStartInfo(encoderPath, "-nostdin " + commandLine)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        var run = new SegmentRun(start, startInfo, segmentPath, logPath);
        try
        {
            run._log.WriteLine(encoderPath + " " + startInfo.Arguments);
            run._log.WriteLine();
            run._process.Start();
        }
        catch
        {
            run.Dispose();
            throw;
        }

        run._process.BeginErrorReadLine();
        _ = run.WatchAsync(firstSegment, ended);
        return run;
    }

    /// <summary>
    /// Stops the run.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        try
        {
            // ffmpeg starts no processes of its own, and looking for some costs a tenth of a second.
            _process.Kill();
            _process.WaitForExit(StopTimeout);
        }
        catch (InvalidOperationException)
        {
            // It never started.
        }

        _process.Dispose();
        CloseLog();
    }

    private void OnErrorOutput(object sender, DataReceivedEventArgs line)
    {
        lock (_lock)
        {
            if (line.Data is not null && !_logClosed)
            {
                _log.WriteLine(line.Data);
            }
        }
    }

    private void CloseLog()
    {
        lock (_lock)
        {
            if (_logClosed)
            {
                return;
            }

            _logClosed = true;
        }

        _log.Dispose();
    }

    // Notes each segment as it appears, until the process has ended and written its last one.
    private async Task WatchAsync(Action<TimeSpan> firstSegment, Action<RunState> ended)
    {
        try
        {
            bool exited;
            do
            {
                exited = _process.HasExited;
                while (File.Exists(_segmentPath(_next)))
                {
                    var now = DateTime.UtcNow;
                    bool first;
                    lock (_lock)
                    {
                        first = _firstAt is null;
                        _firstAt ??= now;
                        _lastAt = now;
                        _next++;
                    }

                    if (first)
                    {
                        firstSegment(now - StartedAt);
                    }
                }

                if (!exited)
                {
                    await Task.Delay(PollInterval).ConfigureAwait(false);
                }
            }
            while (!exited);

            // Lets the error output finish before the log closes.
            await _process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Stopped and released.
        }
        finally
        {
            lock (_lock)
            {
                _ended = true;
            }

            CloseLog();
            ended(State);
        }
    }
}
