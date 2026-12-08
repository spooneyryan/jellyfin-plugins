using System;
using Jellyfin.Plugin.TrackNames.Api.Models;

namespace Jellyfin.Plugin.TrackNames.Settings;

/// <summary>
/// The settings behind the Settings tab: read without the Anthropic API key, changed with it write-only.
/// </summary>
public interface ITrackNamesSettings
{
    /// <summary>
    /// Gets the saved settings; of the API key, only whether one is set.
    /// </summary>
    /// <returns>The settings.</returns>
    TrackNamesSettingsDto Read();

    /// <summary>
    /// Changes the settings: each field given replaces the saved one after every field is checked, so a refused value
    /// changes nothing.
    /// </summary>
    /// <param name="change">The fields to change.</param>
    /// <param name="changedBy">The administrator who saves, for the log; null for an API key.</param>
    /// <returns>The settings as saved.</returns>
    /// <exception cref="Kit.Api.PluginException">400 for a value the settings can't take, saying which field.</exception>
    TrackNamesSettingsDto Change(TrackNamesSettingsChangeDto change, Guid? changedBy);
}
