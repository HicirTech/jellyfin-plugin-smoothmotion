using Jellyfin.Plugin.SmoothMotion.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SmoothMotion.Api;

/// <summary>
/// Serves the script that adds the 60 fps choice to the web client's quality list.
/// </summary>
[ApiController]
[Route("SmoothMotion")]
public class SmoothMotionController : ControllerBase
{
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
}
