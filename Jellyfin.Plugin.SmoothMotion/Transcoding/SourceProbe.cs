using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// Asks ffprobe about a source's video, once per file.
/// </summary>
internal sealed class SourceProbe
{
    // An entry is a few hundred bytes; past this many the oldest are of no use anyway.
    private const int MaxEntries = 1000;

    // ffprobe reads a file's index, which takes milliseconds; a file that takes longer is not worth waiting for.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<(string Path, int Index, DateTime Written), SourceVideo?> _known = new();
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<SourceProbe> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SourceProbe"/> class.
    /// </summary>
    /// <param name="mediaEncoder">The server's media encoder, which knows where ffprobe is.</param>
    /// <param name="logger">The logger.</param>
    public SourceProbe(IMediaEncoder mediaEncoder, ILogger<SourceProbe> logger)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    /// <summary>
    /// Gets what ffprobe tells about a video stream in a local file.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="videoIndex">The index of the video stream.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The video, or <c>null</c> when ffprobe could not tell.</returns>
    public async Task<SourceVideo?> GetAsync(string path, int videoIndex, CancellationToken cancellationToken)
    {
        var key = (path, videoIndex, File.GetLastWriteTimeUtc(path));
        if (_known.TryGetValue(key, out var video))
        {
            return video;
        }

        video = await ProbeAsync(path, videoIndex, cancellationToken).ConfigureAwait(false);
        if (_known.Count >= MaxEntries)
        {
            _known.Clear();
        }

        _known[key] = video;
        return video;
    }

    private async Task<SourceVideo?> ProbeAsync(string path, int videoIndex, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        var startInfo = new ProcessStartInfo(_mediaEncoder.ProbePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        foreach (var argument in new[]
        {
            "-v", "error", "-select_streams", videoIndex.ToString(CultureInfo.InvariantCulture),
            "-show_entries", "format=start_time:stream=start_time,r_frame_rate,avg_frame_rate,sample_aspect_ratio,width,height", "-of", "json", path
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            _logger.LogWarning(ex, "Could not start ffprobe for {Path}", path);
            return null;
        }

        try
        {
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0 ? SourceVideo.Parse(output) : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or JsonException)
        {
            process.Kill();
            _logger.LogWarning(ex, "Could not read the video of {Path}", path);
            return null;
        }
    }
}
