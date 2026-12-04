using System;
using Jellyfin.Plugin.SmoothMotion.Playback;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace Jellyfin.Plugin.SmoothMotion.Web;

/// <summary>
/// Puts the plugin's middleware in front of the server's own pipeline.
/// </summary>
internal sealed class MiddlewareStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<IndexHtmlScriptMiddleware>();
            app.UseMiddleware<PlaybackInfoMiddleware>();
            app.UseMiddleware<SegmentMiddleware>();
            next(app);
        };
    }
}
