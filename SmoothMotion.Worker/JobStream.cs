using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace SmoothMotion.Worker;

/// <summary>
/// Runs a job's pipeline and copies its output into the HTTP response.
/// </summary>
/// <remarks>
/// The pipeline lives as long as its reader: when the server's ffmpeg disconnects, after a seek or a stop,
/// the whole process tree is killed.
/// </remarks>
internal static class JobStream
{
    private const string MediaType = "video/mp2t";

    /// <summary>
    /// Runs a job until its output ends, the reader goes away or the device's next job replaces it.
    /// </summary>
    /// <param name="claimed">The job and the token that stops it.</param>
    /// <param name="options">The worker settings.</param>
    /// <param name="context">The HTTP context to stream into.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>A task that ends with the stream.</returns>
    public static async Task RunAsync(ClaimedJob claimed, WorkerOptions options, HttpContext context, ILogger logger)
    {
        var job = claimed.Job;
        var started = Stopwatch.GetTimestamp();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { "-c", PipelineCommand.Script(job, options) },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };
        process.Start();
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        logger.LogInformation(
            "Interpolating {Width}x{Height} from {SourceRate} to {TargetRate} fps, starting at {Seek}, {Decoding}",
            job.Width,
            job.Height,
            job.SourceRate,
            job.TargetRate,
            job.Seek ?? "0",
            options.VaapiDevice is null ? "in software" : "on " + options.VaapiDevice);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, claimed.Stop);
        context.Response.ContentType = MediaType;
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(context.Response.Body, stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (stop.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            // The reader went away, which is how a stop ends the stream, or the device moved on to a new job.
        }
        finally
        {
            Stop(process);
        }

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        var seconds = (int)Stopwatch.GetElapsedTime(started).TotalSeconds;
        if (claimed.Stop.IsCancellationRequested)
        {
            logger.LogInformation("Stopped after {Seconds} s: the device started a new job", seconds);
        }
        else if (context.RequestAborted.IsCancellationRequested)
        {
            logger.LogInformation("Stopped after {Seconds} s: the reader went away", seconds);
        }
        else if (process.ExitCode != 0)
        {
            logger.LogWarning("Failed after {Seconds} s with exit code {ExitCode}: {Errors}", seconds, process.ExitCode, (await errors.ConfigureAwait(false)).Trim());
        }
        else
        {
            logger.LogInformation("Finished after {Seconds} s", seconds);
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // It has exited already.
        }
    }
}
