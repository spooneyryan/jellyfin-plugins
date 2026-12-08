namespace Jellyfin.Plugin.TrackNames.Configuration;

/// <summary>
/// Gives services the current plugin configuration without depending on the static plugin instance.
/// </summary>
internal interface IPluginConfigurationProvider
{
    /// <summary>
    /// Gets the current configuration.
    /// </summary>
    /// <returns>The configuration; defaults when the plugin instance isn't available.</returns>
    PluginConfiguration GetConfiguration();

    /// <summary>
    /// Saves the settings as they are, the API key included (<see cref="Plugin.SaveSettings"/>): for the Settings tab.
    /// </summary>
    /// <param name="configuration">The settings to save.</param>
    void Save(PluginConfiguration configuration);
}
