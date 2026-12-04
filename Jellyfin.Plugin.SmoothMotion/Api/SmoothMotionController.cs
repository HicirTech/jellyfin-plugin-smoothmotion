using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.SmoothMotion.Playback;
using Jellyfin.Plugin.SmoothMotion.Transcoding;
using Jellyfin.Plugin.SmoothMotion.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SmoothMotion.Api;

/// <summary>
/// The web client script, whether interpolation is on, a player's word that it seeks, and the source files
/// the interpolation worker downloads.
/// </summary>
[ApiController]
[Route("SmoothMotion")]
public class SmoothMotionController : ControllerBase
{
    private readonly SourceRegistry _sources;
    private readonly ISeekNotices _seeks;

    /// <summary>
    /// Initializes a new instance of the <see cref="SmoothMotionController"/> class.
    /// </summary>
    /// <param name="sources">The sources the worker may download.</param>
    /// <param name="seeks">Where a player's seeks are told.</param>
    public SmoothMotionController(SourceRegistry sources, ISeekNotices seeks)
    {
        _sources = sources;
        _seeks = seeks;
    }

    /// <summary>
    /// Gets the web client script.
    /// </summary>
    /// <returns>The script.</returns>
    [HttpGet("Client.js")]
    [AllowAnonymous]
    public ActionResult GetClientScript()
    {
        // The URL carries a content version, so the script never changes under a cached URL.
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        return File(ClientScript.Bytes, "application/javascript; charset=utf-8");
    }

    /// <summary>
    /// Gets whether interpolation is set up, so the web client offers it only then.
    /// </summary>
    /// <returns>The status.</returns>
    [HttpGet("Status")]
    [Authorize]
    public ActionResult GetStatus() => Ok(new { Enabled = WorkerSettings.Current is not null });

    /// <summary>
    /// Takes the web client's word that its player has started to seek, so that a segment held back for
    /// its interpolated version goes out at once and the player can ask for the one it now needs.
    /// </summary>
    /// <param name="playSessionId">The play session.</param>
    /// <returns>Nothing.</returns>
    [HttpPost("Seek")]
    [Authorize]
    public ActionResult ReportSeek([FromQuery, Required] string playSessionId)
    {
        _seeks.PlayerSeeks(playSessionId);
        return NoContent();
    }

    /// <summary>
    /// Gets a source file for the worker, with range support so that it can seek.
    /// </summary>
    /// <param name="token">The token the transcode was given.</param>
    /// <returns>The file, or 404 once the transcode has ended.</returns>
    [HttpGet("Source/{token}")]
    [AllowAnonymous]
    public ActionResult GetSource([FromRoute] string token)
        => _sources.TryGet(token, out var path)
            ? PhysicalFile(path, "application/octet-stream", enableRangeProcessing: true)
            : NotFound();
}
