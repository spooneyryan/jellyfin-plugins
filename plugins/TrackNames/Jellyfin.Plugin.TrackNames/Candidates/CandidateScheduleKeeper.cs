using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.TrackNames.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// Keeps the scan task's triggers in line with the <c>CandidateScanSchedule</c> setting: once after Jellyfin's startup,
/// then whenever the settings are saved (the Settings tab and Jellyfin's own plugin page both raise the plugin's
/// <c>ConfigurationChanged</c>).
/// </summary>
internal sealed class CandidateScheduleKeeper : KitBackgroundService
{
    private readonly ITaskManager _taskManager;
    private readonly IPluginConfigurationProvider _configuration;

    /// <summary>
    /// Initializes a new instance of the <see cref="CandidateScheduleKeeper"/> class.
    /// </summary>
    /// <param name="applicationHost">The server, for the startup gate.</param>
    /// <param name="taskManager">Jellyfin's task manager.</param>
    /// <param name="configuration">The settings.</param>
    /// <param name="logger">The logger.</param>
    public CandidateScheduleKeeper(IServerApplicationHost applicationHost, ITaskManager taskManager, IPluginConfigurationProvider configuration, ILogger<CandidateScheduleKeeper> logger)
        : base(applicationHost, logger)
    {
        ArgumentNullException.ThrowIfNull(taskManager);
        ArgumentNullException.ThrowIfNull(configuration);
        _taskManager = taskManager;
        _configuration = configuration;
    }

    /// <summary>
    /// Sets the triggers to the setting's when they don't fit it; never throws.
    /// </summary>
    internal void Keep()
    {
        try
        {
            CandidateScanSchedule.Apply(_taskManager, _configuration.GetConfiguration().CandidateScanSchedule, Logger);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Track Names couldn't set the schedule of its scan for unnamed commentary tracks");
        }
    }

    /// <inheritdoc />
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        Keep();
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return;
        }

        plugin.ConfigurationChanged += OnConfigurationChanged;
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration e) => Keep();
}
