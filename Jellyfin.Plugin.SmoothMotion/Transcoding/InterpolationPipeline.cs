using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// The processes that decode a source and interpolate it into a named pipe, which the server's own ffmpeg reads.
/// </summary>
/// <remarks>
/// The pipeline lives as long as the server's ffmpeg: it stops when that process exits, which is also
/// how a seek or a stopped playback ends it.
/// </remarks>
internal sealed class InterpolationPipeline : IDisposable
{
    // Read and write for the owner only: the server's ffmpeg runs as the same user.
    private const uint FifoMode = 0b110_000_000;

    private readonly Process _process;
    private readonly string _fifoPath;
    private readonly ILogger _logger;
    private int _stopped;

    private InterpolationPipeline(Process process, string fifoPath, ILogger logger)
    {
        _process = process;
        _fifoPath = fifoPath;
        _logger = logger;
        _ = WatchAsync();
    }

    /// <summary>
    /// Creates the named pipe and starts decoding and interpolating into it.
    /// </summary>
    /// <param name="plan">What to interpolate.</param>
    /// <param name="fifoPath">Where to create the named pipe.</param>
    /// <param name="ffmpegPath">The ffmpeg the server uses.</param>
    /// <param name="logger">The logger to report failures to.</param>
    /// <returns>The running pipeline.</returns>
    /// <exception cref="IOException">The named pipe cannot be created.</exception>
    public static InterpolationPipeline Start(InterpolationPlan plan, string fifoPath, string ffmpegPath, ILogger logger)
    {
        if (NativeMethods.MakeFifo(fifoPath, FifoMode) != 0)
        {
            throw new IOException($"Cannot create the named pipe {fifoPath}: error {Marshal.GetLastPInvokeError()}");
        }

        // The decoder writes to the interpolator, whose output opens the pipe; that open waits until
        // the server's ffmpeg opens the other end.
        var script = ShellCommand(plan.DecoderCommand(ffmpegPath))
            + " | " + ShellCommand(plan.InterpolatorCommand(InterpolationRuntime.Executable, InterpolationRuntime.MvTools))
            + " > " + ShellWord(fifoPath);
        var process = new Process
        {
            StartInfo = new ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { "-c", script },
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };

        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            File.Delete(fifoPath);
            throw;
        }

        return new InterpolationPipeline(process, fifoPath, logger);
    }

    /// <summary>
    /// Stops the pipeline once the server's ffmpeg, the pipe's reader, has exited.
    /// </summary>
    /// <param name="reader">The server's ffmpeg process, or <c>null</c> when it never started.</param>
    public void StopAfter(Process? reader)
    {
        if (reader is null)
        {
            Dispose();
            return;
        }

        _ = StopAfterAsync(reader);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // It has exited already.
        }

        File.Delete(_fifoPath);
    }

    private static string ShellCommand(IEnumerable<string> words) => string.Join(' ', words.Select(ShellWord));

    // Single quotes keep everything literal; a quote inside ends the quoting, adds an escaped one and resumes.
    private static string ShellWord(string word) => "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private async Task StopAfterAsync(Process reader)
    {
        try
        {
            await reader.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The server has already released the process.
        }

        Dispose();
    }

    private async Task WatchAsync()
    {
        try
        {
            var errors = await _process.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await _process.WaitForExitAsync().ConfigureAwait(false);
            if (_process.ExitCode != 0 && Volatile.Read(ref _stopped) == 0)
            {
                _logger.LogWarning("Interpolation of {FifoPath} failed with exit code {ExitCode}: {Errors}", _fifoPath, _process.ExitCode, errors.Trim());
            }
        }
        finally
        {
            Dispose();
            _process.Dispose();
        }
    }
}
