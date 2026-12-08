using System;
using Jellyfin.Plugin.Kit.Api;

namespace Jellyfin.Plugin.TrackNames.Configuration;

/// <summary>
/// Reads configuration from the running <see cref="Plugin"/> instance, and saves through it.
/// </summary>
internal sealed class PluginConfigurationProvider : IPluginConfigurationProvider
{
    /// <inheritdoc />
    public PluginConfiguration GetConfiguration() => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <inheritdoc />
    public void Save(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var plugin = Plugin.Instance ?? throw PluginException.Unavailable("Track Names isn't loaded, so its settings can't be saved. Restart the server and try again.");
        plugin.SaveSettings(configuration);
    }
}
