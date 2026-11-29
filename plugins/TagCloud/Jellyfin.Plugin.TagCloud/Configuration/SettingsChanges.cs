using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.TagCloud.Index;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TagCloud.Configuration;

/// <summary>
/// Logs what a save of the settings changed (none of them is a secret), and asks for a rebuild of the index when a source
/// the index doesn't hold was turned on, so its first visitor needn't wait for the count.
/// </summary>
/// <remarks>
/// Jellyfin's <c>ConfigurationChanged</c> says neither who saved nor what changed: this keeps the values of the last save
/// and compares. The server's own log line of the request says who.
/// </remarks>
internal sealed class SettingsChanges
{
    private static readonly PropertyInfo[] Settings = typeof(PluginConfiguration)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.DeclaringType == typeof(PluginConfiguration) && p.CanRead && p.CanWrite)
        .OrderBy(p => p.Name, StringComparer.Ordinal)
        .ToArray();

    private readonly TagCloudIndex _index;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private PluginConfiguration _last;

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsChanges"/> class.
    /// </summary>
    /// <param name="current">The settings as they are now.</param>
    /// <param name="index">The index, for a source turned on.</param>
    /// <param name="logger">The logger.</param>
    public SettingsChanges(PluginConfiguration current, TagCloudIndex index, ILogger logger)
    {
        _last = Copy(current);
        _index = index;
        _logger = logger;
    }

    /// <summary>
    /// Describes what differs between two sets of settings.
    /// </summary>
    /// <param name="before">The settings before.</param>
    /// <param name="after">The settings after.</param>
    /// <returns>"Name: old → new" for each setting that differs, by name.</returns>
    public static IReadOnlyList<string> Describe(PluginConfiguration before, PluginConfiguration after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return Settings
            .Select(p => (p.Name, Before: Text(p.GetValue(before)), After: Text(p.GetValue(after))))
            .Where(s => !string.Equals(s.Before, s.After, StringComparison.Ordinal))
            .Select(s => s.Name + ": " + s.Before + " → " + s.After)
            .ToList();
    }

    /// <summary>
    /// Handles a save of the settings.
    /// </summary>
    /// <param name="saved">The settings saved; null is ignored.</param>
    public void Saved(PluginConfiguration? saved)
    {
        if (saved is null)
        {
            return;
        }

        PluginConfiguration before;
        lock (_lock)
        {
            before = _last;
            _last = Copy(saved);
        }

        var changes = Describe(before, saved);
        if (changes.Count == 0)
        {
            _logger.LogDebug("Tag Cloud settings saved with no change");
            return;
        }

        _logger.LogInformation("Tag Cloud settings saved: {Changes}", string.Join("; ", changes));
        var current = _index.Current;
        var turnedOn = TagCloudIndex.EnabledSources(saved).Except(TagCloudIndex.EnabledSources(before)).ToList();
        if (turnedOn.Any(source => current is null || !current.Words.ContainsKey(source)))
        {
            _logger.LogInformation("Counting the {Sources} cloud for the first time: the Tag Cloud index is rebuilt", string.Join(", ", turnedOn));
            _index.RequestRebuild(IndexBuildReason.SourceTurnedOn);
        }
    }

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    private static PluginConfiguration Copy(PluginConfiguration settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var copy = new PluginConfiguration();
        foreach (var setting in Settings)
        {
            setting.SetValue(copy, setting.GetValue(settings));
        }

        return copy;
    }
}
