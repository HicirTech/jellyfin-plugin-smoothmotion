using System;
using System.Text.RegularExpressions;

namespace SmoothMotion.Worker;

/// <summary>
/// A job as the plugin sends it: the body of <c>POST /jobs</c>, written by the plugin's InterpolationJob.
/// </summary>
/// <param name="Source">Where to download the source.</param>
/// <param name="Seek">The position to start at, as ffmpeg writes it, or <c>null</c> for the start.</param>
/// <param name="VideoIndex">The index of the video stream in the source.</param>
/// <param name="Width">The output width.</param>
/// <param name="Height">The output height.</param>
/// <param name="SourceRate">The source frame rate as a fraction, such as <c>30000/1001</c>.</param>
/// <param name="TargetRate">The output frame rate as a fraction, such as <c>60000/1001</c>.</param>
/// <param name="Client">The device that plays it; its next job replaces this one.</param>
internal sealed partial record JobRequest(Uri Source, string? Seek, int VideoIndex, int Width, int Height, string SourceRate, string TargetRate, string Client)
{
    private const int MaxWidth = 3840;
    private const int MaxHeight = 2160;
    private const int MaxClientLength = 256;

    /// <summary>
    /// Gets a value indicating whether every field holds what the pipeline can use.
    /// </summary>
    public bool IsValid
        => Source is { IsAbsoluteUri: true } && (Source.Scheme == Uri.UriSchemeHttp || Source.Scheme == Uri.UriSchemeHttps)
            && (Seek is null || SeekPattern().IsMatch(Seek))
            && VideoIndex >= 0
            && Width is > 0 and <= MaxWidth && Width % 2 == 0
            && Height is > 0 and <= MaxHeight && Height % 2 == 0
            && SourceRate is not null && RatePattern().IsMatch(SourceRate)
            && TargetRate is not null && RatePattern().IsMatch(TargetRate)
            && !string.IsNullOrEmpty(Client) && Client.Length <= MaxClientLength;

    /// <summary>
    /// Gets the numerator and denominator of a validated rate.
    /// </summary>
    /// <param name="rate">The rate, such as <c>30000/1001</c>.</param>
    /// <returns>Both parts as written.</returns>
    public static (string Numerator, string Denominator) Parts(string rate)
    {
        var slash = rate.IndexOf('/', StringComparison.Ordinal);
        return (rate[..slash], rate[(slash + 1)..]);
    }

    [GeneratedRegex(@"^\d{1,3}:\d{2}:\d{2}(\.\d{1,6})?$")]
    private static partial Regex SeekPattern();

    [GeneratedRegex(@"^[1-9]\d{0,6}/[1-9]\d{0,6}$")]
    private static partial Regex RatePattern();
}
