using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// The C library calls the plugin makes.
/// </summary>
internal static partial class NativeMethods
{
    /// <summary>
    /// Creates a named pipe.
    /// </summary>
    /// <param name="path">The path of the pipe.</param>
    /// <param name="mode">Its permission bits.</param>
    /// <returns>0 on success; -1 with the error in the last P/Invoke error otherwise.</returns>
    [LibraryImport("libc", EntryPoint = "mkfifo", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int MakeFifo(string path, uint mode);
}
