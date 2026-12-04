using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.SmoothMotion.Transcoding;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.SmoothMotion.Playback;

/// <summary>
/// Turns a playback request that carries the interpolation marker into a 60 fps transcode.
/// </summary>
/// <remarks>
/// The request is changed to rule out direct play and video stream copy, and the transcoding URL in
/// the answer gets <c>Framerate=60</c>, which the transcode manager recognises. Videos that are 60 fps
/// already, or that cannot be interpolated, play as the request would have played them anyway.
/// </remarks>
internal sealed partial class PlaybackInfoMiddleware
{
    // 1080p is the largest size measured to interpolate in real time; larger sources are scaled down to it.
    private const int MaxHeight = 1080;
    private const int MaxWidth = 1920;

    // A segment is served once the next one has begun, so playback waits for two segments of interpolated
    // video. Measured cold starts: 7.0 s with the default 3-second segments, 4.6 s with 2, 2.5 s with 1.
    private const int SegmentSeconds = 1;

    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly RequestDelegate _next;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ILogger<PlaybackInfoMiddleware> _logger;

    public PlaybackInfoMiddleware(RequestDelegate next, IMediaSourceManager mediaSourceManager, ILogger<PlaybackInfoMiddleware> logger)
    {
        _next = next;
        _mediaSourceManager = mediaSourceManager;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (WorkerSettings.Current is null
            || PlaybackInfoPath().Match(request.Path.Value ?? string.Empty) is not { Success: true } match
            || !Guid.TryParse(match.Groups["id"].Value, out var itemId)
            || !await HasMarkerAsync(request).ConfigureAwait(false)
            || _mediaSourceManager.GetMediaStreams(itemId).FirstOrDefault(stream => stream.Type == MediaStreamType.Video) is not { } video
            || !InterpolationRequest.CanInterpolate(video))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        _logger.LogInformation("Playing {ItemId} interpolated to {FrameRate} fps", itemId, InterpolationRequest.TargetFrameRate);
        ForceVideoTranscode(request);
        await RewriteTranscodingUrlsAsync(context, video.Height > MaxHeight).ConfigureAwait(false);
    }

    private static async Task<bool> HasMarkerAsync(HttpRequest request)
    {
        if (long.TryParse(request.Query["MaxStreamingBitrate"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bitrate))
        {
            return InterpolationRequest.IsMarked(bitrate);
        }

        // Clients built on the SDK send the options in the body instead of the query.
        if (request.ContentLength is not > 0 || request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
        {
            return false;
        }

        request.EnableBuffering();
        var body = await JsonNode.ParseAsync(request.Body, NodeOptions).ConfigureAwait(false);
        request.Body.Position = 0;
        return body?["MaxStreamingBitrate"] is JsonValue value && value.TryGetValue(out long posted) && InterpolationRequest.IsMarked(posted);
    }

    // The query wins over the body for these options, so setting them here holds for either kind of client.
    private static void ForceVideoTranscode(HttpRequest request)
    {
        var query = QueryHelpers.ParseQuery(request.QueryString.Value);
        query["EnableDirectPlay"] = "false";
        query["EnableDirectStream"] = "false";
        query["AllowVideoStreamCopy"] = "false";
        request.QueryString = QueryString.Create(query);
    }

    private async Task RewriteTranscodingUrlsAsync(HttpContext context, bool scaleDown)
    {
        // The answer is rewritten below, so ask for it uncompressed.
        context.Request.Headers.Remove(HeaderNames.AcceptEncoding);

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var body = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK
            && JsonNode.Parse(body, NodeOptions) is JsonObject answer
            && answer["MediaSources"] is JsonArray sources)
        {
            foreach (var source in sources.OfType<JsonObject>())
            {
                if (source["TranscodingUrl"] is JsonValue value && value.TryGetValue(out string? url))
                {
                    source["TranscodingUrl"] = AskForSmoothVideo(url, scaleDown);
                }
            }

            body = System.Text.Encoding.UTF8.GetBytes(answer.ToJsonString());
        }

        context.Response.ContentLength = body.Length;
        await original.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
    }

    private static string AskForSmoothVideo(string url, bool scaleDown)
    {
        if (!FramerateParameter().IsMatch(url))
        {
            url += string.Create(CultureInfo.InvariantCulture, $"&Framerate={InterpolationRequest.TargetFrameRate}");
        }

        if (scaleDown && !MaxHeightParameter().IsMatch(url))
        {
            url += string.Create(CultureInfo.InvariantCulture, $"&MaxWidth={MaxWidth}&MaxHeight={MaxHeight}");
        }

        if (!SegmentLengthParameter().IsMatch(url))
        {
            url += string.Create(CultureInfo.InvariantCulture, $"&SegmentLength={SegmentSeconds}");
        }

        return url;
    }

    [GeneratedRegex(@"/Items/(?<id>[0-9a-f-]{32,36})/PlaybackInfo$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackInfoPath();

    [GeneratedRegex(@"[?&]Framerate=", RegexOptions.IgnoreCase)]
    private static partial Regex FramerateParameter();

    [GeneratedRegex(@"[?&]MaxHeight=", RegexOptions.IgnoreCase)]
    private static partial Regex MaxHeightParameter();

    [GeneratedRegex(@"[?&]SegmentLength=", RegexOptions.IgnoreCase)]
    private static partial Regex SegmentLengthParameter();
}
