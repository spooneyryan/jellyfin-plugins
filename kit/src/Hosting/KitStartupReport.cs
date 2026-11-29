using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Kit.Diagnostics;
using Jellyfin.Plugin.Kit.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kit.Hosting;

/// <summary>
/// The one Information line that says a plugin is running: its name and version, the server's Jellyfin version and
/// the line the build is for, and what it registered (pages, maintenance steps, Diagnostics entries, which include
/// its stores). Logged under <c>Jellyfin.Plugin.&lt;X&gt;.Kit.Startup</c> when Jellyfin builds its web pipeline, after
/// every plugin's <c>RegisterServices</c> (<see cref="IndexHtmlInjectionStartupFilter"/> calls it, and every plugin
/// registers that filter). Reads only what is already registered: it creates no store, step or page.
/// </summary>
internal static class KitStartupReport
{
    /// <summary>The logger component name (<see cref="KitOptions.GetLoggerCategory"/>).</summary>
    public const string LoggerComponent = "Startup";

    /// <summary>
    /// Writes the line. Never throws: it runs while the server builds its pipeline.
    /// </summary>
    /// <param name="services">The server's services.</param>
    /// <param name="options">The plugin's kit options.</param>
    /// <param name="logger">The logger (<see cref="LoggerComponent"/>).</param>
    public static void Log(IServiceProvider services, KitOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        try
        {
            var abi = services.GetService<KitAbiStatus>();
            logger.LogInformation(
                "{Plugin} {Version} is running on Jellyfin {Server}, built for Jellyfin {Target}; pages: {Pages}; maintenance steps: {Steps}; Diagnostics entries: {Sources}",
                options.PluginName,
                IndexHtmlMarkers.Version(options.PluginAssembly),
                abi?.Server ?? "unknown",
                abi?.Target ?? "unknown",
                List(options.Pages.Select(p => p.Key)),
                List(services.GetServices<KitComponent<IKitMaintenanceStep>>().Select(c => c.Name)),
                List(services.GetServices<IKitDiagnosticsSource>().Select(s => s.Key)));
        }
        catch (Exception ex)
        {
            // Only a log line is lost; the plugin runs on.
            logger.LogDebug(ex, "The {Plugin} start-up summary couldn't be written", options.PluginName);
        }
    }

    private static string List(IEnumerable<string> names)
    {
        var list = names.ToList();
        return list.Count == 0 ? "none" : string.Join(", ", list);
    }
}
