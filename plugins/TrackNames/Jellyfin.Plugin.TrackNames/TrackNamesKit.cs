using System;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.TrackNames.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.TrackNames;

/// <summary>
/// Track Names' identity for the shared kit.
/// </summary>
internal static class TrackNamesKit
{
    /// <summary>
    /// Gets the kit options. The tests check them with <see cref="KitOptions.Validate"/>.
    /// </summary>
    /// <remarks>
    /// The plugin is admin-only. Its ClientScript carries the item menu's <b>Rename audio tracks…</b> entry and its dialog
    /// and nothing else, so it is added to <c>index.html</c> only while <c>EnableWebUi</c> is on; the plugin takes the
    /// browsers' anchor reports while <c>ReportWebAnchorProblems</c> is on. It has no user pages and no user-owned store, so
    /// the options the kit reads for those (<c>Pages</c>, <c>DeletedUserPolicy</c>) keep the kit's defaults.
    /// </remarks>
    public static KitOptions Options { get; } = new()
    {
        PluginName = "Track Names",
        RoutePrefix = "TrackNames",
        Prefix = "jftn",
        SchemaPrefix = "TrackNames",
        DataFolder = "tracknames",
        PluginAssembly = typeof(TrackNamesKit).Assembly,
        PluginId = Guid.Parse(Plugin.PluginId),

        // Read on every index.html request, so the setting applies without a restart.
        WebUiEnabled = services => Configuration(services).EnableWebUi,

        // Whether the ClientHealth endpoint records reports of missing jellyfin-web anchors.
        ReportWebAnchorProblems = services => Configuration(services).ReportWebAnchorProblems,
    };

    private static PluginConfiguration Configuration(IServiceProvider services)
        => services.GetRequiredService<IPluginConfigurationProvider>().GetConfiguration();
}
