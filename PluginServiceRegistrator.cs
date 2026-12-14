using System;
using System.Linq;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FastSTRM;

/// <summary>
/// Registers plugin services via Jellyfin's DI pipeline.
/// Decorates <see cref="IMediaSourceManager"/> with <see cref="MediaSourceInterceptor"/>
/// and registers <see cref="ProbeService"/> as a hosted singleton.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // Register ProbeService as singleton + hosted service for ItemAdded event lifecycle
        serviceCollection.AddSingleton<StrmTargetChangeProvider>();
        serviceCollection.AddSingleton<ProbeService>();
        serviceCollection.AddSingleton<IHostedService>(sp => sp.GetRequiredService<ProbeService>());

        Decorate<IMediaSourceManager>(serviceCollection, (sp, inner, ownsInner) => new MediaSourceInterceptor(
            inner,
            sp.GetRequiredService<ILogger<MediaSourceInterceptor>>(),
            ownsInner,
            sp.GetRequiredService<ILibraryManager>(),
            sp.GetRequiredService<IFileSystem>(),
            (item, timeout, ct) => sp.GetRequiredService<ProbeService>().ProbeItemAsync(item, timeout, ct),
            targetChangeProvider: sp.GetRequiredService<StrmTargetChangeProvider>()));
        Decorate<IMediaEncoder>(serviceCollection, (sp, inner, ownsInner) => new ProbeMediaEncoder(
            inner, sp.GetRequiredService<ILogger<ProbeMediaEncoder>>(), ownsInner));
    }

    private static void Decorate<T>(IServiceCollection services, Func<IServiceProvider, T, bool, T> createDecorator)
        where T : class
    {
        // Last registration wins in Jellyfin's DI container.
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(T));
        if (descriptor is null)
        {
            return;
        }

        services.Remove(descriptor);
        services.Add(new ServiceDescriptor(
            typeof(T),
            sp =>
            {
                if (descriptor.ImplementationInstance is T instance)
                {
                    return createDecorator(sp, instance, false);
                }

                var inner = descriptor.ImplementationFactory?.Invoke(sp)
                    ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!);
                return createDecorator(sp, (T)inner, true);
            },
            descriptor.Lifetime));
    }
}
