using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kit.Hosting;

/// <summary>
/// What a registration's factory asks the service provider for again and again: a logger and the plugin's clock.
/// <c>AddKit</c> registers the <see cref="KitOptions"/> they read.
/// </summary>
/// <remarks>
/// <para>Logger categories follow one rule in every plugin:</para>
/// <list type="bullet">
/// <item><description>A class of the plugin logs under its own full type name, as Jellyfin's own classes do:
/// <c>Jellyfin.Plugin.&lt;Name&gt;.&lt;Folder&gt;.&lt;Class&gt;</c>. It takes <c>ILogger&lt;TClass&gt;</c> when dependency
/// injection builds it, and gets <see cref="PluginLogger{T}"/> when a registration's factory builds it. An admin who
/// sets <c>Jellyfin.Plugin.&lt;Name&gt;.&lt;Folder&gt;</c> to Debug gets that feature's lines.</description></item>
/// <item><description>A kit class is compiled into every plugin under the same type name, so it logs under
/// <c>Jellyfin.Plugin.&lt;Name&gt;.Kit.&lt;Component&gt;</c> (<see cref="KitLogger"/>, <see cref="KitLogComponents"/>):
/// the category says which plugin's copy wrote the line. A plugin's class that wraps one of the kit's stores hands
/// that store its logger, so its own few lines about the file are under <c>...Kit.Storage</c> too.</description></item>
/// </list>
/// </remarks>
internal static class KitServiceProviderExtensions
{
    /// <summary>
    /// Gets the logger of a kit component, <c>Jellyfin.Plugin.&lt;Name&gt;.Kit.&lt;Component&gt;</c>: for the kit's own
    /// classes and for a logger a plugin hands to one (a store's, <see cref="KitLogComponents.Storage"/>).
    /// </summary>
    /// <param name="services">The server's service provider.</param>
    /// <param name="component">The component, one of <see cref="KitLogComponents"/> or a kit class's <c>LoggerComponent</c>.</param>
    /// <returns>The logger.</returns>
    public static ILogger KitLogger(this IServiceProvider services, string component)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<KitOptions>().CreateLogger(services.GetRequiredService<ILoggerFactory>(), component);
    }

    /// <summary>
    /// Gets the logger of one of the plugin's own classes, for a registration's factory that builds the class itself:
    /// the category is the class's full name, the same an injected <c>ILogger&lt;T&gt;</c> has.
    /// </summary>
    /// <typeparam name="T">The class that logs.</typeparam>
    /// <param name="services">The server's service provider.</param>
    /// <returns>The logger.</returns>
    public static ILogger<T> PluginLogger<T>(this IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<ILoggerFactory>().CreateLogger<T>();
    }

    /// <summary>
    /// Gets the plugin's clock (<see cref="KitOptions.Clock"/>): the time every lifecycle rule goes by, which a
    /// developer build can move.
    /// </summary>
    /// <param name="services">The server's service provider.</param>
    /// <returns>The clock.</returns>
    public static TimeProvider KitClock(this IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<KitOptions>().Clock(services);
    }
}
