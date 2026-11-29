using System;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.LibraryMaintenance.Configuration;
using Jellyfin.Plugin.LibraryMaintenance.Move;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.LibraryMaintenance;

/// <summary>
/// Library Maintenance's identity for the shared kit.
/// </summary>
internal static class LibraryMaintenanceKit
{
    /// <summary>
    /// Gets the kit options. The tests check them with <see cref="KitOptions.Validate"/>.
    /// </summary>
    /// <remarks>
    /// The plugin's ClientScript carries Move's item-menu entry and dialog and nothing else, so it is added to
    /// <c>index.html</c> only while <c>EnableWebUi</c> is on and the server can move media (Windows); the plugin takes the
    /// browsers' anchor reports while <c>ReportWebAnchorProblems</c> is on. It has no user pages and no store, so the
    /// options the kit reads for those (<c>Pages</c>, <c>DeletedUserPolicy</c>) keep the kit's defaults.
    /// </remarks>
    public static KitOptions Options { get; } = new()
    {
        PluginName = "Library Maintenance",
        RoutePrefix = "LibraryMaintenance",
        Prefix = "jflm",
        SchemaPrefix = "LibraryMaintenance",
        DataFolder = "librarymaintenance",
        PluginAssembly = typeof(LibraryMaintenanceKit).Assembly,
        PluginId = Guid.Parse(Plugin.PluginId),

        // Read on every index.html request, so the setting applies without a restart. On a server that isn't Windows the
        // script could only offer an entry that never appears, so it isn't added at all.
        WebUiEnabled = services => Configuration(services).EnableWebUi && services.GetRequiredService<MoveFeature>().IsSupportedOs,

        // Whether the ClientHealth endpoint records reports of missing jellyfin-web anchors.
        ReportWebAnchorProblems = services => Configuration(services).ReportWebAnchorProblems,
    };

    private static PluginConfiguration Configuration(IServiceProvider services)
        => services.GetRequiredService<IPluginConfigurationProvider>().GetConfiguration();
}
