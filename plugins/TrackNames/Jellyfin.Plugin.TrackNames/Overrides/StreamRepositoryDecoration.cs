using System;
using System.Linq;
using Jellyfin.Plugin.Kit.Hosting;
using MediaBrowser.Controller.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// Puts <see cref="MediaStreamRepositoryDecorator"/> in place of Jellyfin's <see cref="IMediaStreamRepository"/>, as
/// spike TR-S1 proved on 12.4: plugin registrators run after the server's own registrations
/// (<c>ApplicationHost.cs:490-492</c>; the server registers <c>MediaStreamRepository</c> as a singleton at <c>:563</c>),
/// so the last registration of the interface is the server's. Its implementation type is registered as itself, and the
/// interface's registration is replaced by the decorator around it.
/// </summary>
/// <remarks>
/// It wraps only a singleton given by its type (or by an instance). Anything else (a factory, another plugin's
/// decorator, a keyed or scoped registration in a later Jellyfin) is left alone: no decorator, and the
/// <c>ItemUpdated</c> fallback puts names back after each save instead. <see cref="DecoratorStatus.Reason"/> says why,
/// and the plugin logs it once at startup. Either way <see cref="StreamRows"/> is registered: the repository the
/// plugin writes through, past the decorator.
/// </remarks>
internal static class StreamRepositoryDecoration
{
    /// <summary>The variable that, in a Debug build, turns the decorator off, to try the fallback in a sandbox.</summary>
    public const string DebugSwitch = "TRACKNAMES_DEBUG_NO_DECORATOR";

    /// <summary>
    /// Registers the decorator when it can, <see cref="StreamRows"/> and the <see cref="DecoratorStatus"/>.
    /// </summary>
    /// <param name="services">The services, after the server's own.</param>
    /// <param name="turnedOff">Whether the decorator is turned off (the Debug switch).</param>
    /// <returns>The status.</returns>
    public static DecoratorStatus Register(IServiceCollection services, bool turnedOff)
    {
        ArgumentNullException.ThrowIfNull(services);
        var existing = services.LastOrDefault(d => d.ServiceType == typeof(IMediaStreamRepository));
        Func<IServiceProvider, IMediaStreamRepository>? inner = null;
        string? reason = null;
        if (turnedOff)
        {
            reason = "Turned off for testing (" + DebugSwitch + ").";
        }
        else if (existing is null)
        {
            reason = "Jellyfin registered no stream repository.";
        }
        else if (existing.IsKeyedService || existing.Lifetime != ServiceLifetime.Singleton)
        {
            reason = "Jellyfin's stream repository isn't a plain singleton (" + existing.Lifetime + (existing.IsKeyedService ? ", keyed" : string.Empty) + ").";
        }
        else if (existing.ImplementationType is { } type && typeof(IMediaStreamRepository).IsAssignableFrom(type))
        {
            services.Add(ServiceDescriptor.Singleton(type, type));
            inner = provider => (IMediaStreamRepository)provider.GetRequiredService(type);
        }
        else if (existing.ImplementationInstance is IMediaStreamRepository instance)
        {
            inner = _ => instance;
        }
        else
        {
            reason = "Jellyfin's stream repository is made by a factory (perhaps another plugin's), which Track Names doesn't wrap.";
        }

        if (inner is null)
        {
            var status = DecoratorStatus.NotRegistered(reason!);
            services.AddSingleton(status);
            services.AddSingleton(static provider => new StreamRows(provider.GetRequiredService<IMediaStreamRepository>()));
            return status;
        }

        var active = DecoratorStatus.Active();
        services.AddSingleton(active);
        services.AddSingleton(provider => new StreamRows(inner(provider)));
        services.Remove(existing!);
        services.AddSingleton<IMediaStreamRepository>(static provider => new MediaStreamRepositoryDecorator(
            provider.GetRequiredService<StreamRows>().Repository,
            provider.GetRequiredService<DecoratorStatus>(),
            () => provider.GetService<OverrideApplier>(),
            provider.GetService<ILoggerFactory>()?.CreateLogger<MediaStreamRepositoryDecorator>()));
        return active;
    }

    /// <summary>
    /// Gets whether the Debug switch is set: only in a Debug build, never in a release.
    /// </summary>
    /// <returns>Whether the decorator is to be left out.</returns>
    public static bool TurnedOffForTesting()
    {
#if DEBUG
        return Environment.GetEnvironmentVariable(DebugSwitch) is "1" or "true";
#else
        return false;
#endif
    }
}
