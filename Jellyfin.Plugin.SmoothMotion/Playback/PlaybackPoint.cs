using System;

namespace Jellyfin.Plugin.SmoothMotion.Playback;

/// <summary>
/// Where a player was at one moment.
/// </summary>
/// <param name="At">The moment.</param>
/// <param name="Position">Its position in seconds.</param>
/// <param name="Paused">Whether it was paused.</param>
internal readonly record struct PlaybackPoint(DateTime At, decimal Position, bool Paused);
