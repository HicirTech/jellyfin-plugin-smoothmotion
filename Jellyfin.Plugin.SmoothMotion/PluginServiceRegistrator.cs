using System;
using System.Linq;
using Jellyfin.Plugin.SmoothMotion.Playback;
using Jellyfin.Plugin.SmoothMotion.Transcoding;
using Jellyfin.Plugin.SmoothMotion.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmoothMotion;

/// <summary>
/// Registers the plugin's services with the server.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<SourceRegistry>();
        serviceCollection.AddSingleton<WorkerClient>();
        serviceCollection.AddSingleton<SourceProbe>();
        serviceCollection.AddSingleton<StartFailures>();
        serviceCollection.AddSingleton<InterpolatedSessions>();
        serviceCollection.AddSingleton<ISeekNotices>(provider => provider.GetRequiredService<InterpolatedSessions>());
        serviceCollection.AddTransient<IStartupFilter, MiddlewareStartupFilter>();
        DecorateTranscodeManager(serviceCollection);
    }

    // Every transcode starts through ITranscodeManager.StartFfMpeg, so wrapping the server's
    // implementation is how interpolated video gets in. The server's registration has to exist by now;
    // without it nothing is wrapped and transcodes run as before.
    private static void DecorateTranscodeManager(IServiceCollection services)
    {
        var original = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(ITranscodeManager) && !descriptor.IsKeyedService);
        if (original is null)
        {
            return;
        }

        services.Remove(original);
        services.AddSingleton<ITranscodeManager>(provider => new InterpolatingTranscodeManager(
            CreateOriginal(original, provider),
            provider.GetRequiredService<InterpolatedSessions>(),
            provider.GetRequiredService<StartFailures>(),
            provider.GetRequiredService<ILogger<InterpolatingTranscodeManager>>()));
    }

    private static ITranscodeManager CreateOriginal(ServiceDescriptor original, IServiceProvider provider)
        => (ITranscodeManager)(original.ImplementationInstance
            ?? original.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, original.ImplementationType!));
}
