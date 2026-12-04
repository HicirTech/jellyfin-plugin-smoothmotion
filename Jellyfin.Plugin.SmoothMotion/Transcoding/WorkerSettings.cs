using System;
using System.Diagnostics.CodeAnalysis;
using Jellyfin.Plugin.SmoothMotion.Configuration;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// The worker the plugin hands interpolation to, read from the plugin configuration.
/// </summary>
/// <param name="Worker">The worker's base address.</param>
/// <param name="Token">The secret the worker expects.</param>
/// <param name="Server">This server's base address as the worker reaches it.</param>
internal sealed record WorkerSettings(Uri Worker, string Token, Uri Server)
{
    /// <summary>
    /// Gets the settings of the running plugin, or <c>null</c> while they are incomplete.
    /// </summary>
    public static WorkerSettings? Current => Plugin.Instance?.Configuration is { } configuration ? From(configuration) : null;

    /// <summary>
    /// Reads the settings from a configuration.
    /// </summary>
    /// <param name="configuration">The plugin configuration.</param>
    /// <returns>The settings, or <c>null</c> when an address or the token is missing or invalid.</returns>
    public static WorkerSettings? From(PluginConfiguration configuration)
        => !string.IsNullOrWhiteSpace(configuration.WorkerToken)
            && TryBaseAddress(configuration.WorkerAddress, out var worker)
            && TryBaseAddress(configuration.ServerAddress, out var server)
            ? new WorkerSettings(worker, configuration.WorkerToken.Trim(), server)
            : null;

    /// <inheritdoc />
    public override string ToString() => $"worker {Worker}, server {Server}";

    // A trailing slash makes relative paths append to the address instead of replacing its last segment.
    private static bool TryBaseAddress(string address, [NotNullWhen(true)] out Uri? uri)
        => Uri.TryCreate(address.Trim().TrimEnd('/') + "/", UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
