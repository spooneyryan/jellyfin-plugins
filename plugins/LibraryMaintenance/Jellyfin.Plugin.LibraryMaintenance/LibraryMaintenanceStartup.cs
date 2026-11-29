using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.LibraryMaintenance.Configuration;
using Jellyfin.Plugin.LibraryMaintenance.Move;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LibraryMaintenance;

/// <summary>
/// Writes one Information line once the server has started: the plugin's version and which of its halves are on, so a
/// log says why the Move entry is absent (off in the settings, or a server that isn't Windows).
/// </summary>
internal sealed class LibraryMaintenanceStartup : KitBackgroundService
{
    private readonly IPluginConfigurationProvider _configuration;
    private readonly MoveFeature _move;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryMaintenanceStartup"/> class.
    /// </summary>
    /// <param name="applicationHost">The server, for the start-up gate.</param>
    /// <param name="configuration">The settings.</param>
    /// <param name="move">Whether Move can plan on this server.</param>
    /// <param name="logger">The logger (this class's own).</param>
    public LibraryMaintenanceStartup(IServerApplicationHost applicationHost, IPluginConfigurationProvider configuration, MoveFeature move, ILogger<LibraryMaintenanceStartup> logger)
        : base(applicationHost, logger)
    {
        _configuration = configuration;
        _move = move;
    }

    /// <summary>
    /// Gets the line's three states for the given settings and server, as the line words them.
    /// </summary>
    /// <param name="configuration">The settings.</param>
    /// <param name="supportedOs">Whether the server is one Move can plan on.</param>
    /// <returns>Duplicates, Move preview and the web client script, each "on" or why not.</returns>
    public static (string Duplicates, string Move, string WebUi) States(PluginConfiguration configuration, bool supportedOs)
    {
        var duplicates = configuration.DuplicatesEnabled ? "on" : "off in the settings";
        var move = !supportedOs ? "not available: the server isn't Windows" : configuration.MoveEnabled ? "on" : "off in the settings";
        var webUi = !supportedOs ? "not added: the server isn't Windows" : configuration.EnableWebUi ? "on" : "off in the settings";
        return (duplicates, move, webUi);
    }

    /// <inheritdoc />
    protected override Task RunAsync(CancellationToken stoppingToken)
    {
        var (duplicates, move, webUi) = States(_configuration.GetConfiguration(), _move.IsSupportedOs);
        Logger.LogInformation(
            "Library Maintenance {Version} is ready: Duplicates {Duplicates}, Move preview {Move}, web client script {WebUi}",
            typeof(LibraryMaintenanceStartup).Assembly.GetName().Version?.ToString() ?? "unknown",
            duplicates,
            move,
            webUi);
        return Task.CompletedTask;
    }
}
