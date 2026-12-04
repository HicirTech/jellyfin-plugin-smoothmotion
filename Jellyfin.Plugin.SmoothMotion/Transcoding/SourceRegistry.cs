using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// The source files the worker may download, each behind a random token for as long as its transcode runs.
/// </summary>
/// <remarks>
/// The token is the only permission the download needs, so the worker never holds a server API key and
/// no secret reaches a command line or a log.
/// </remarks>
public sealed class SourceRegistry
{
    private const int TokenBytes = 16;

    private readonly ConcurrentDictionary<string, string> _paths = new(StringComparer.Ordinal);

    /// <summary>
    /// Makes a file downloadable.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The token that names it.</returns>
    public string Add(string path)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(TokenBytes));
        _paths[token] = path;
        return token;
    }

    /// <summary>
    /// Looks up the file a token names.
    /// </summary>
    /// <param name="token">The token.</param>
    /// <param name="path">The file.</param>
    /// <returns><c>true</c> while the token is valid.</returns>
    public bool TryGet(string token, [NotNullWhen(true)] out string? path) => _paths.TryGetValue(token, out path);

    /// <summary>
    /// Ends a token.
    /// </summary>
    /// <param name="token">The token.</param>
    public void Remove(string token) => _paths.TryRemove(token, out _);
}
