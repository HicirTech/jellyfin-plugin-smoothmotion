using System.IO;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// The interpolator and the libraries it runs on, in the <c>runtime</c> folder next to the plugin.
/// </summary>
/// <remarks>native/build-runtime.sh builds the folder.</remarks>
internal static class InterpolationRuntime
{
    private static readonly string Folder = Path.Combine(
        Path.GetDirectoryName(typeof(InterpolationRuntime).Assembly.Location) ?? string.Empty,
        "runtime");

    /// <summary>
    /// Gets the interpolator program.
    /// </summary>
    public static string Executable { get; } = Path.Combine(Folder, "smoothmotion-interp");

    /// <summary>
    /// Gets the MVTools library the interpolator loads.
    /// </summary>
    public static string MvTools { get; } = Path.Combine(Folder, "mvtools.so");

    /// <summary>
    /// Gets a value indicating whether the runtime is in place.
    /// </summary>
    public static bool IsInstalled => File.Exists(Executable) && File.Exists(MvTools);
}
