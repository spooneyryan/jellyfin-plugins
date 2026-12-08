using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Settings;
using Jellyfin.Plugin.TrackNames.Tests.Settings;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Configuration;

/// <summary>
/// A save through Jellyfin's own <c>POST /Plugins/{id}/Configuration</c> (<see cref="Plugin.UpdateConfiguration"/>): Jellyfin
/// reads the JSON into new settings, so a setting the JSON leaves out arrives as its default. The Settings tab's rules
/// check it field by field: a refused field keeps its saved value with a warning naming it, the key is always kept, and
/// one line names what changed.
/// </summary>
[Collection(PluginInstanceCollection.Name)]
public sealed class JellyfinSaveTests
{
    private const string Key = "sk-ant-test-key-0001";

    [Fact]
    public void ValuesTheRulesRefuse_KeepTheirSavedValues_EachWithAWarning()
    {
        using var folder = new TempDirectory();
        var (plugin, logger) = NewPlugin(folder.Path);
        plugin.SaveSettings(SettingsRulesTests.NonDefault);

        // A review's POST: every value out of range, the folder a device path, and the list null.
        plugin.UpdateConfiguration(Posted(
            """
            {"EnableContextMenu":false,"SetCommentaryFlag":false,"Mp4KeepOriginalUntilChecked":false,"AutoApply":true,
             "MaxSearchesPerItem":100000,"MonthlyCapUsd":-50,"AutoApplyMinConfidence":0,"AutoApplyTarget":"Elsewhere",
             "Model":"x y <script>","NamePattern":"","GenericNameWords":null,"MkvToolNixFolder":"//?/C:/Tools",
             "CandidateScanSchedule":"Hourly","AnthropicApiKey":"sk-ant-other","EnableWebUi":false,"ReportWebAnchorProblems":false}
            """));

        var saved = plugin.Configuration;
        foreach (var setting in SettingsRulesTests.Settings)
        {
            Assert.True(SettingsRulesTests.Same(setting.GetValue(SettingsRulesTests.NonDefault), setting.GetValue(saved)), setting.Name);
        }

        Assert.Equal(
            ["MkvToolNixFolder", "NamePattern", "GenericNameWords", "CandidateScanSchedule", "Model", "MaxSearchesPerItem", "MonthlyCapUsd", "AutoApplyTarget", "AutoApplyMinConfidence"],
            logger.At(LogLevel.Warning).Select(e => e.Message.Split(' ')[3]));
        Assert.All(logger.At(LogLevel.Warning), e => Assert.Contains("from Jellyfin's plugin page and kept its saved value: ", e.Message, StringComparison.Ordinal));
        Assert.Equal("Track Names' settings were saved from Jellyfin's plugin page: nothing changed", Assert.Single(logger.At(LogLevel.Information)).Message);
        Assert.All(logger.Entries, e => Assert.DoesNotContain("sk-ant", e.Message, StringComparison.Ordinal));
        Assert.All(logger.Entries, e => Assert.DoesNotContain("<script>", e.Message, StringComparison.Ordinal));

        // The file on disk, as a restart reads it.
        var reloaded = NewPlugin(folder.Path).Plugin.Configuration;
        foreach (var setting in SettingsRulesTests.Settings)
        {
            Assert.True(SettingsRulesTests.Same(setting.GetValue(SettingsRulesTests.NonDefault), setting.GetValue(reloaded)), setting.Name);
        }
    }

    [Fact]
    public void ASettingTheJsonLeavesOut_ArrivesAsItsDefault_AndAMissingListIsKept()
    {
        using var folder = new TempDirectory();
        var (plugin, logger) = NewPlugin(folder.Path);
        plugin.SaveSettings(SettingsRulesTests.NonDefault);

        plugin.UpdateConfiguration(Posted("{\"Model\":\"claude-b\"}"));

        var saved = plugin.Configuration;
        Assert.Equal("claude-b", saved.Model);
        Assert.Equal(PluginConfiguration.DefaultNamePattern, saved.NamePattern);
        Assert.Equal(string.Empty, saved.MkvToolNixFolder);
        Assert.True(saved.EnableContextMenu);
        Assert.Equal(SettingsRulesTests.NonDefault.GenericNameWords, saved.GenericNameWords);
        Assert.Equal(Key, saved.AnthropicApiKey);
        Assert.Contains("GenericNameWords", Assert.Single(logger.At(LogLevel.Warning)).Message, StringComparison.Ordinal);

        // An empty list is a list: taken.
        plugin.UpdateConfiguration(Posted(JsonSerializer.Serialize(saved).Replace("\"GenericNameWords\":[\"eng\",\"dts\"]", "\"GenericNameWords\":[]", StringComparison.Ordinal)));
        Assert.Empty(plugin.Configuration.GenericNameWords);
        Assert.Equal("Track Names' settings were saved from Jellyfin's plugin page: GenericNameWords", logger.At(LogLevel.Information).Last().Message);
    }

    [Fact]
    public void EverySetting_ButTheKey_IsSavedAlone_InItsSavedForm()
    {
        foreach (var setting in SettingsRulesTests.Settings)
        {
            using var folder = new TempDirectory();
            var (plugin, logger) = NewPlugin(folder.Path);
            plugin.SaveSettings(SettingsRulesTests.NonDefault);

            // What Jellyfin's GET gives, with one setting changed, as its POST sends it back.
            plugin.UpdateConfiguration(Posted(JsonSerializer.Serialize(SettingsRulesTests.With(SettingsRulesTests.NonDefault, setting, SettingsRulesTests.Other))));

            Assert.Empty(logger.At(LogLevel.Warning));
            var line = Assert.Single(logger.At(LogLevel.Information)).Message;
            if (setting.Name == nameof(PluginConfiguration.AnthropicApiKey))
            {
                Assert.Equal(Key, plugin.Configuration.AnthropicApiKey);
                Assert.EndsWith(": nothing changed", line, StringComparison.Ordinal);
            }
            else
            {
                Assert.True(SettingsRulesTests.Same(setting.GetValue(SettingsRulesTests.Other), setting.GetValue(plugin.Configuration)), setting.Name);
                Assert.Equal("Track Names' settings were saved from Jellyfin's plugin page: " + setting.Name, line);
            }
        }

        // The saved form: the same canonical values the Settings tab saves.
        using var other = new TempDirectory();
        var (canonical, _) = NewPlugin(other.Path);
        var (given, saved) = OperatingSystem.IsWindows() ? (" C:/Tools/MKV/ ", @"C:\Tools\MKV") : (" /opt/tools/mkv/ ", "/opt/tools/mkv");
        canonical.UpdateConfiguration(Posted("{\"MkvToolNixFolder\":\"" + given + "\",\"CandidateScanSchedule\":\"daily\",\"AutoApplyTarget\":\"file\",\"GenericNameWords\":[\"eng\",\"ENG\",\" \"]}"));
        Assert.Equal(saved, canonical.Configuration.MkvToolNixFolder);
        Assert.Equal("Daily", canonical.Configuration.CandidateScanSchedule);
        Assert.Equal("File", canonical.Configuration.AutoApplyTarget);
        Assert.Equal(["eng"], canonical.Configuration.GenericNameWords);
    }

    [Fact]
    public async Task BothSaves_RunOneAtATime()
    {
        using var folder = new TempDirectory();
        var (plugin, _) = NewPlugin(folder.Path);
        var store = new PluginStore(plugin);
        var service = new SettingsService(store, NullLogger<SettingsService>.Instance);

        // While one save runs, neither a Jellyfin save nor a Settings tab save starts.
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() => SettingsRules.OneSaveAtATime(() =>
        {
            inside.Set();
            release.Wait(TestContext.Current.CancellationToken);
            return 0;
        }), TestContext.Current.CancellationToken);
        inside.Wait(TestContext.Current.CancellationToken);

        var jellyfin = Task.Run(() => plugin.UpdateConfiguration(Posted("{\"Model\":\"claude-b\",\"GenericNameWords\":[]}")), TestContext.Current.CancellationToken);
        var tab = Task.Run(() => service.Change(new TrackNamesSettingsChangeDto { AnthropicApiKey = Key }, null), TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(jellyfin.IsCompleted);
        Assert.False(tab.IsCompleted);

        release.Set();
        await Task.WhenAll(holder, jellyfin, tab);
        Assert.Equal("claude-b", plugin.Configuration.Model);
        Assert.Equal(Key, plugin.Configuration.AnthropicApiKey);
    }

    private static PluginConfiguration Posted(string json) => JsonSerializer.Deserialize<PluginConfiguration>(json)!;

    private static (Plugin Plugin, ListLogger<Plugin> Logger) NewPlugin(string folder)
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetReturnsDefault(folder);
        var logger = new ListLogger<Plugin>();
        return (new Plugin(paths.Object, new XmlFileSerializer(), logger), logger);
    }

    private sealed class PluginStore(Plugin plugin) : IPluginConfigurationProvider
    {
        public PluginConfiguration GetConfiguration() => plugin.Configuration;

        public void Save(PluginConfiguration configuration) => plugin.SaveSettings(configuration);
    }
}
