using System;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.LibraryMaintenance.Settings;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LibraryMaintenance.Configuration;

/// <summary>
/// Reads configuration from the running <see cref="Plugin"/> instance, and relays its saves
/// (<see cref="Plugin.UpdateConfiguration"/>).
/// </summary>
internal sealed class PluginConfigurationProvider : IPluginConfigurationProvider, IDisposable
{
    private readonly ILogger<PluginConfigurationProvider> _logger;

    // Whether the save being relayed came through Save (the Settings tab, which logs its own line), per thread: Jellyfin's
    // own form saves through Plugin.UpdateConfiguration directly.
    private readonly ThreadLocal<bool> _saving = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfigurationProvider"/> class.
    /// </summary>
    /// <param name="logger">The logger (this class's own).</param>
    public PluginConfigurationProvider(ILogger<PluginConfigurationProvider> logger)
    {
        _logger = logger;
        Plugin.ConfigurationSaved += OnSaved;
    }

    /// <inheritdoc />
    public event EventHandler<PluginConfigurationChangedEventArgs>? Changed;

    /// <inheritdoc />
    public PluginConfiguration GetConfiguration() => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <inheritdoc />
    public void Save(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var plugin = Plugin.Instance ?? throw PluginException.Unavailable("Library Maintenance isn't loaded, so its settings can't be saved. Restart the server and try again.");
        _saving.Value = true;
        try
        {
            plugin.UpdateConfiguration(configuration);
        }
        finally
        {
            _saving.Value = false;
        }
    }

    /// <summary>
    /// Stops relaying the plugin's saves.
    /// </summary>
    public void Dispose()
    {
        Plugin.ConfigurationSaved -= OnSaved;
        _saving.Dispose();
    }

    // Internal for the tests, which raise a save without Jellyfin.
    internal void OnSaved(object? sender, PluginConfigurationChangedEventArgs e)
    {
        if (!_saving.Value)
        {
            // Jellyfin's own POST /Plugins/{id}/Configuration: none of the Settings tab's rules ran. Field names only, no
            // values (folder paths stay out of the log).
            var fields = SettingsRules.Diff(e.Previous, e.Current, static _ => null).Select(static c => c.Field).ToList();
            _logger.LogInformation(
                "Library Maintenance's settings were saved from Jellyfin's plugin page: {Fields}",
                fields.Count == 0 ? "no field of the Settings tab changed" : string.Join(", ", fields));
        }

        // Each listener on its own: the file is written by now, so a listener's failure must neither turn the save into an
        // error nor keep the next listener from hearing of it.
        foreach (var listener in Changed?.GetInvocationList() ?? [])
        {
            try
            {
                ((EventHandler<PluginConfigurationChangedEventArgs>)listener).Invoke(this, e);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Library Maintenance saved its settings, but couldn't apply them everywhere at once; restart the server if the Duplicates tab looks out of date");
            }
        }
    }
}
