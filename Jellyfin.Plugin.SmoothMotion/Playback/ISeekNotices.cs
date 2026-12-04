namespace Jellyfin.Plugin.SmoothMotion.Playback;

/// <summary>
/// Takes word from a player that it has started to seek.
/// </summary>
/// <remarks>
/// A browser's own HLS player finishes the segment it is loading before it asks for the one a seek needs,
/// and that segment may be held back for its interpolated version. The server only learns of the seek from
/// the next request, so the web client script says so at once.
/// </remarks>
public interface ISeekNotices
{
    /// <summary>
    /// Notes that the player of a play session has started to seek.
    /// </summary>
    /// <param name="playSessionId">The play session.</param>
    void PlayerSeeks(string playSessionId);
}
