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
/// The request is changed to rule out direct play and video stream copy and to ask for MPEG-TS segments,
/// and the transcoding URL in the answer gets <c>Framerate=60</c>, which the transcode manager recognises.
/// Videos that are 60 fps already, that cannot be interpolated or whose transcode did not start, and
/// players that take no MPEG-TS segments play as they do at the web client's highest quality: the marker
/// is a bitrate, and the server would hold them to it.
/// </remarks>
internal sealed partial class PlaybackInfoMiddleware
{
    // 1080p is the largest size measured to interpolate in real time; larger sources are scaled down to it.
    private const int MaxHeight = 1080;
    private const int MaxWidth = 1920;

    // A segment is served once the next one has begun, so playback waits for two segments of interpolated
    // video. Measured cold starts: 7.0 s with the default 3-second segments, 4.6 s with 2, 2.5 s with 1.
    private const int SegmentSeconds = 1;

    // The highest bitrate in the web client's quality list, which is also what its device profile names
    // as the most it takes.
    private const int HighestBitrate = 120_000_000;

    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly RequestDelegate _next;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly StartFailures _failures;
    private readonly ILogger<PlaybackInfoMiddleware> _logger;

    public PlaybackInfoMiddleware(RequestDelegate next, IMediaSourceManager mediaSourceManager, StartFailures failures, ILogger<PlaybackInfoMiddleware> logger)
    {
        _next = next;
        _mediaSourceManager = mediaSourceManager;
        _failures = failures;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (WorkerSettings.Current is null
            || PlaybackInfoPath().Match(request.Path.Value ?? string.Empty) is not { Success: true } match
            || !Guid.TryParse(match.Groups["id"].Value, out var itemId)
            || await ReadMarkedAsync(request).ConfigureAwait(false) is not { } posted)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (_mediaSourceManager.GetMediaStreams(itemId).FirstOrDefault(stream => stream.Type == MediaStreamType.Video) is not { } video
            || !InterpolationRequest.CanInterpolate(video))
        {
            await PlayWithoutInterpolationAsync(context).ConfigureAwait(false);
            return;
        }

        if (_failures.Find(itemId, DateTime.UtcNow, out var first))
        {
            _logger.LogInformation("Not interpolating {ItemId}: its transcode did not start a while ago", itemId);
            if (first)
            {
                AllowDirectPlay(request);
            }

            await PlayWithoutInterpolationAsync(context).ConfigureAwait(false);
            return;
        }

        if (!KeepTransportStreamSegments(posted))
        {
            _logger.LogInformation("Not interpolating {ItemId}: its player does not take MPEG-TS segments", itemId);
            await PlayWithoutInterpolationAsync(context).ConfigureAwait(false);
            return;
        }

        _logger.LogInformation("Playing {ItemId} interpolated to {FrameRate} fps", itemId, InterpolationRequest.TargetFrameRate);
        ReplaceBody(request, posted);
        ForceVideoTranscode(request);
        await RewriteTranscodingUrlsAsync(context, video.Height > MaxHeight).ConfigureAwait(false);
    }

    /// <summary>
    /// Leaves a posted device profile only its MPEG-TS way of taking a video as HLS, so that the server
    /// transcodes into segments a player can join across the session's two tracks.
    /// </summary>
    /// <remarks>
    /// hls.js, which the web client plays with in every browser but Safari, hands fMP4 segments to the
    /// browser as they are, audio and video in one buffer. Where a segment of one track follows one of the
    /// other and their audio does not meet to the frame, the browser discards the segment's video, and the
    /// player stands still for good. MPEG-TS it takes apart itself, into a buffer each, and closes the gaps.
    /// </remarks>
    /// <param name="posted">The body of the playback request, changed in place.</param>
    /// <returns><c>false</c> when the profile names no such way; it is left as it was then.</returns>
    internal static bool KeepTransportStreamSegments(JsonObject posted)
    {
        if (posted["DeviceProfile"]?["TranscodingProfiles"] is not JsonArray profiles
            || !profiles.Any(profile => IsHlsVideo(profile) && IsTransportStream(profile)))
        {
            return false;
        }

        for (var index = profiles.Count - 1; index >= 0; index--)
        {
            if (IsHlsVideo(profiles[index]) && !IsTransportStream(profiles[index]))
            {
                profiles.RemoveAt(index);
            }
        }

        return true;
    }

    /// <summary>
    /// Makes a transcoding URL of the server's ask for 60 fps video in one-second segments.
    /// </summary>
    /// <param name="url">The URL.</param>
    /// <param name="scaleDown">Whether the source is larger than what can be interpolated.</param>
    /// <returns>The URL, unchanged when it is not for HLS in MPEG-TS segments.</returns>
    internal static string AskForSmoothVideo(string url, bool scaleDown)
    {
        if (!TransportStreamSegments().IsMatch(url))
        {
            return url;
        }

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

    /// <summary>
    /// Makes the query of a playback request ask for the highest bitrate the web client offers.
    /// </summary>
    /// <remarks>
    /// The quality list can only pass on a bitrate, so the choice is one, and the server takes a bitrate
    /// for the most a player wants: a video above it is transcoded down to it instead of played as it is.
    /// Measured with video at 144 fps and 20.2 Mbit/s, which is not interpolated: the server transcoded it
    /// for the choice's 20 Mbit/s, and that transcode never showed a picture.
    /// </remarks>
    /// <param name="query">The query, with its question mark.</param>
    /// <returns>The query with that bitrate in place of the one it named, or added to it.</returns>
    internal static string WithoutBitrateLimit(string? query)
    {
        var options = QueryHelpers.ParseQuery(query);
        options["MaxStreamingBitrate"] = HighestBitrate.ToString(CultureInfo.InvariantCulture);
        return QueryString.Create(options).Value ?? string.Empty;
    }

    // Gets the body of a request that carries the marker. The web client sends the bitrate in the query
    // and its device profile in the body; clients built on the SDK send both in the body.
    private static async Task<JsonObject?> ReadMarkedAsync(HttpRequest request)
    {
        var inQuery = long.TryParse(request.Query["MaxStreamingBitrate"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bitrate);
        if ((inQuery && !InterpolationRequest.IsMarked(bitrate))
            || request.ContentLength is not > 0
            || request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
        {
            return null;
        }

        request.EnableBuffering();
        var body = await JsonNode.ParseAsync(request.Body, NodeOptions).ConfigureAwait(false);
        request.Body.Position = 0;
        return body is JsonObject posted
            && (inQuery || (posted["MaxStreamingBitrate"] is JsonValue value && value.TryGetValue(out long inBody) && InterpolationRequest.IsMarked(inBody)))
            ? posted
            : null;
    }

    private static void ReplaceBody(HttpRequest request, JsonObject posted)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(posted.ToJsonString());
        request.Body = new MemoryStream(body);
        request.ContentLength = body.Length;
    }

    private static bool IsHlsVideo(JsonNode? profile)
        => Is(profile?["Type"], "Video") && Is(profile?["Protocol"], "hls");

    private static bool IsTransportStream(JsonNode? profile) => Is(profile?["Container"], "ts");

    private static bool Is(JsonNode? node, string text)
        => node is JsonValue value && value.TryGetValue(out string? named) && string.Equals(named, text, StringComparison.OrdinalIgnoreCase);

    // The query wins over the body for these options, so setting them here holds for either kind of client.
    // Audio copy is ruled out too, but in the stream's requests, see SegmentMiddleware: the web client
    // tries a playback that failed once more only while its address leaves one kind of copy open.
    private static void ForceVideoTranscode(HttpRequest request)
    {
        var query = QueryHelpers.ParseQuery(request.QueryString.Value);
        query["EnableDirectPlay"] = "false";
        query["EnableDirectStream"] = "false";
        query["AllowVideoStreamCopy"] = "false";
        request.QueryString = QueryString.Create(query);
    }

    // After a playback that failed, the web client asks again with playing the file itself ruled out, as
    // if that had failed. Here it was the plugin that ruled it out, so this request gets it back.
    private static void AllowDirectPlay(HttpRequest request)
    {
        var query = QueryHelpers.ParseQuery(request.QueryString.Value);
        query["EnableDirectPlay"] = "true";
        query["EnableDirectStream"] = "true";
        query["AllowVideoStreamCopy"] = "true";
        query["AllowAudioStreamCopy"] = "true";
        request.QueryString = QueryString.Create(query);
    }

    // A video that plays without interpolation is not held to the choice's bitrate. The query wins over
    // the body for it, as for the options above.
    private Task PlayWithoutInterpolationAsync(HttpContext context)
    {
        context.Request.QueryString = new QueryString(WithoutBitrateLimit(context.Request.QueryString.Value));
        return _next(context);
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

    [GeneratedRegex(@"/Items/(?<id>[0-9a-f-]{32,36})/PlaybackInfo$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackInfoPath();

    [GeneratedRegex(@"[?&]Framerate=", RegexOptions.IgnoreCase)]
    private static partial Regex FramerateParameter();

    [GeneratedRegex(@"[?&]MaxHeight=", RegexOptions.IgnoreCase)]
    private static partial Regex MaxHeightParameter();

    [GeneratedRegex(@"[?&]SegmentLength=", RegexOptions.IgnoreCase)]
    private static partial Regex SegmentLengthParameter();

    [GeneratedRegex(@"\.m3u8\?(.*&)?SegmentContainer=ts(&|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TransportStreamSegments();
}
