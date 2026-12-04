using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SmoothMotion.Configuration;

/// <summary>
/// Where the interpolation worker runs and how it reaches this server. Interpolation stays off until all three are set.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the worker's address, such as <c>http://worker-host:8791</c>.
    /// </summary>
    public string WorkerAddress { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the secret the worker was started with.
    /// </summary>
    public string WorkerToken { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets this server's address as the worker reaches it, such as <c>http://jellyfin-host:8096</c>.
    /// </summary>
    public string ServerAddress { get; set; } = string.Empty;
}
