using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// Pauses and resumes another process, which .NET cannot do by itself.
/// </summary>
internal static class ProcessSignal
{
    // The numbers Linux gives these signals on x86-64 and arm64.
    private const int Continue = 18;
    private const int Stop = 19;

    /// <summary>
    /// Pauses a process until <see cref="Resume"/>.
    /// </summary>
    /// <param name="process">The process.</param>
    /// <returns><c>true</c> when it is paused; <c>false</c> when it has ended or this is not Linux.</returns>
    public static bool Pause(Process process) => Send(process, Stop);

    /// <summary>
    /// Lets a paused process go on.
    /// </summary>
    /// <param name="process">The process.</param>
    public static void Resume(Process process) => Send(process, Continue);

    private static bool Send(Process process, int signal)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            return !process.HasExited && Kill(process.Id, signal) == 0;
        }
        catch (InvalidOperationException)
        {
            // It was never started, or has been released.
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Kill(int process, int signal);
}
