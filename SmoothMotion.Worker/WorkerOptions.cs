using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SmoothMotion.Worker;

/// <summary>
/// The worker's settings, from environment variables.
/// </summary>
/// <remarks>
/// SMOOTHMOTION_TOKEN (required) is the secret the plugin sends; SMOOTHMOTION_MAX_JOBS (default 1) bounds
/// the jobs running at once; SMOOTHMOTION_VAAPI_DEVICE (default /dev/dri/renderD128, empty for none) is the
/// GPU that decodes and encodes; SMOOTHMOTION_FFMPEG and SMOOTHMOTION_RUNTIME locate ffmpeg and the interpolator.
/// </remarks>
internal sealed class WorkerOptions
{
    private const string BearerPrefix = "Bearer ";
    private const string DefaultVaapiDevice = "/dev/dri/renderD128";
    private const string DefaultFfmpeg = "/usr/lib/jellyfin-ffmpeg/ffmpeg";
    private const string DefaultRuntime = "/opt/smoothmotion/runtime";

    private readonly byte[] _token;

    private WorkerOptions(byte[] token, int maxJobs, string? vaapiDevice, string ffmpeg, string runtime)
    {
        _token = token;
        MaxJobs = maxJobs;
        VaapiDevice = vaapiDevice;
        Ffmpeg = ffmpeg;
        Runtime = runtime;
    }

    /// <summary>
    /// Gets the number of jobs that may run at once.
    /// </summary>
    public int MaxJobs { get; }

    /// <summary>
    /// Gets the VA-API device, or <c>null</c> to decode and encode in software.
    /// </summary>
    public string? VaapiDevice { get; }

    /// <summary>
    /// Gets the ffmpeg program.
    /// </summary>
    public string Ffmpeg { get; }

    /// <summary>
    /// Gets the folder holding smoothmotion-interp and mvtools.so.
    /// </summary>
    public string Runtime { get; }

    /// <summary>
    /// Reads the settings of this process.
    /// </summary>
    /// <returns>The settings.</returns>
    public static WorkerOptions FromEnvironment() => From(Environment.GetEnvironmentVariable, File.Exists);

    /// <summary>
    /// Reads the settings.
    /// </summary>
    /// <param name="variable">Looks up an environment variable.</param>
    /// <param name="exists">Tells whether a device file exists.</param>
    /// <returns>The settings.</returns>
    /// <exception cref="InvalidOperationException">SMOOTHMOTION_TOKEN is not set.</exception>
    public static WorkerOptions From(Func<string, string?> variable, Func<string, bool> exists)
    {
        var token = variable("SMOOTHMOTION_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Set SMOOTHMOTION_TOKEN to the token the SmoothMotion plugin is configured with.");
        }

        var maxJobs = int.TryParse(variable("SMOOTHMOTION_MAX_JOBS"), out var jobs) && jobs > 0 ? jobs : 1;
        var device = variable("SMOOTHMOTION_VAAPI_DEVICE") ?? DefaultVaapiDevice;
        return new WorkerOptions(
            Encoding.UTF8.GetBytes(token.Trim()),
            maxJobs,
            device.Length > 0 && exists(device) ? device : null,
            variable("SMOOTHMOTION_FFMPEG") ?? DefaultFfmpeg,
            variable("SMOOTHMOTION_RUNTIME") ?? DefaultRuntime);
    }

    /// <summary>
    /// Checks the Authorization header of a request.
    /// </summary>
    /// <param name="authorization">The header value.</param>
    /// <returns><c>true</c> when it carries the token.</returns>
    public bool Authorizes(string? authorization)
        => authorization is not null
            && authorization.StartsWith(BearerPrefix, StringComparison.Ordinal)
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(authorization[BearerPrefix.Length..]), _token);
}
