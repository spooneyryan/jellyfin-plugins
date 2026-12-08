using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Settings;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TrackNames;

/// <summary>
/// The Track Names plugin: names for audio tracks, such as the commentary tracks a file calls "ENG - DOLBY". For
/// administrators only. Built for Jellyfin 12 only.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// The plugin id, shared with <c>build.12.yaml</c> and the plugin manifest.
    /// </summary>
    public const string PluginId = "9eccd8e1-3e90-4015-a66f-304b04fa1285";

    /// <summary>
    /// The name of the Dashboard page (<c>#/configurationpage?name=TrackNames</c>).
    /// </summary>
    public const string PageName = "TrackNames";

    /// <summary>
    /// The name of the page's <c>data-controller</c> module, <c>__plugin/TrackNamesJs</c>: the stub that imports the
    /// AdminScript module and mounts it.
    /// </summary>
    public const string ScriptPageName = "TrackNamesJs";

    private readonly ILogger<Plugin> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
    /// <param name="xmlSerializer">Instance of the <see cref="IXmlSerializer"/> interface.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : this(applicationPaths, xmlSerializer, NullLogger<Plugin>.Instance)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class with the plugin's logger, as Jellyfin's
    /// <c>PluginManager.CreatePluginInstance</c> creates it (<c>ActivatorUtilities</c>), so a save through Jellyfin's own
    /// plugin page logs what it changed and refused.
    /// </summary>
    /// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
    /// <param name="xmlSerializer">Instance of the <see cref="IXmlSerializer"/> interface.</param>
    /// <param name="logger">The logger (this class's own).</param>
    [ActivatorUtilitiesConstructor]
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogger<Plugin> logger)
        : base(applicationPaths, xmlSerializer)
    {
        _logger = logger;
        Instance = this;
        if (KitDuplicateGuard.IsStandingDown)
        {
            // Another copy of the plugin was loaded too and runs instead: Jellyfin's settings serializer is shared by both
            // copies' settings types, so this copy never reads or writes the settings file (KitDuplicateGuard).
            Configuration = new PluginConfiguration();
        }
    }

    /// <summary>
    /// Gets the current plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Track Names";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse(PluginId);

    /// <inheritdoc />
    public override string Description => "Give your audio tracks real names, such as the commentary tracks a file calls ENG - DOLBY.";

    /// <summary>
    /// Saves the settings Jellyfin's own <c>POST /Plugins/{id}/Configuration</c> read from its JSON, by the Settings tab's
    /// rules (<see cref="SettingsRules"/>): a field its rule refuses keeps its saved value, with a warning that names the
    /// field and why, and the saved API key is always kept, since the JSON never carries it. A setting the JSON leaves out
    /// arrives as its default; a missing or null word list is refused and kept. Then one line names the fields that
    /// changed, never a value. It runs as one of <see cref="SettingsRules.OneSaveAtATime"/>'s saves, as the Settings tab's does.
    /// </summary>
    /// <param name="configuration">The settings Jellyfin read.</param>
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        if (configuration is not PluginConfiguration incoming)
        {
            base.UpdateConfiguration(configuration);
            return;
        }

        SettingsRules.OneSaveAtATime(() =>
        {
            var saved = Configuration;
            var next = SettingsRules.CheckJellyfinSave(saved, incoming, out var refused);
            foreach (var (field, reason) in refused)
            {
                // The reason never quotes the key or the folder; the key is never checked here at all.
                _logger.LogWarning("Track Names refused {Field} from Jellyfin's plugin page and kept its saved value: {Reason}", field, reason);
            }

            var fields = SettingsRules.ChangedFields(saved, next);
            base.UpdateConfiguration(next);
            _logger.LogInformation(
                "Track Names' settings were saved from Jellyfin's plugin page: {Fields}",
                fields.Count == 0 ? "nothing changed" : string.Join(", ", fields));
            return fields;
        });
    }

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        if (KitDuplicateGuard.IsStandingDown)
        {
            // The copy that runs shows its own pages.
            return [];
        }

        // The HTML page first (the kit's ordering rule): jellyfin-web opens the first page when none is in the main menu,
        // and the Settings button would otherwise open the script.
        return
        [
            new PluginPageInfo
            {
                Name = PageName,
                DisplayName = Name,
                EnableInMainMenu = true,
                EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.configPage.html", GetType().Namespace)
            },
            new PluginPageInfo
            {
                Name = ScriptPageName,
                EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.TrackNamesJs.js", GetType().Namespace)
            }
        ];
    }

    /// <summary>
    /// Saves the settings. A copy that stands down beside another copy of the plugin (<see cref="KitDuplicateGuard"/>)
    /// refuses: the shared settings serializer belongs to the copy that runs.
    /// </summary>
    /// <param name="config">The settings.</param>
    public override void SaveConfiguration(PluginConfiguration config)
    {
        KitDuplicateGuard.ThrowIfStandingDown(Name);
        base.SaveConfiguration(config);
    }

    /// <summary>
    /// Saves the settings as given, the API key included: the Settings tab's save, which has already checked every field
    /// and decided the key, inside <see cref="SettingsRules.OneSaveAtATime"/>.
    /// </summary>
    /// <param name="configuration">The settings.</param>
    internal void SaveSettings(PluginConfiguration configuration) => base.UpdateConfiguration(configuration);
}
