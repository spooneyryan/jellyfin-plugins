using System;
using System.IO;
using System.Text.Json;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Configuration;
using MediaBrowser.Common.Configuration;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Configuration;

/// <summary>
/// The settings' defaults, and the Anthropic API key's write-only rule where Jellyfin itself handles the
/// settings: no JSON carries the key (Jellyfin's <c>GET /Plugins/{id}/Configuration</c>), the settings file keeps it,
/// and a save through Jellyfin's <c>POST /Plugins/{id}/Configuration</c> keeps the stored key.
/// </summary>
[Collection(PluginInstanceCollection.Name)]
public sealed class PluginConfigurationTests
{
    private const string Key = "sk-ant-api03-test-key-0123456789";

    [Fact]
    public void TheDefaults_AreThePlansOnes()
    {
        var configuration = new PluginConfiguration();

        Assert.True(configuration.EnableContextMenu);
        Assert.Equal(string.Empty, configuration.MkvToolNixFolder);
        Assert.True(configuration.SetCommentaryFlag);
        Assert.Equal("Commentary with {people}", configuration.NamePattern);
        Assert.Equal("Weekly", configuration.CandidateScanSchedule);
        Assert.Equal(string.Empty, configuration.AnthropicApiKey);
        Assert.Equal("claude-opus-5-5", configuration.Model);
        Assert.Equal(8, configuration.MaxSearchesPerItem);
        Assert.Equal(10m, configuration.MonthlyCapUsd);
        Assert.False(configuration.AutoApply);
        Assert.Equal("Jellyfin", configuration.AutoApplyTarget);
        Assert.Equal(0.85, configuration.AutoApplyMinConfidence);
        Assert.True(configuration.EnableWebUi);
        Assert.True(configuration.ReportWebAnchorProblems);

        // The usual language, codec and channel words, each once.
        Assert.Subset(new System.Collections.Generic.HashSet<string>(configuration.GenericNameWords, StringComparer.Ordinal), new System.Collections.Generic.HashSet<string>(["ENG", "English", "DOLBY", "Digital", "DTS", "5.1", "Stereo"], StringComparer.Ordinal));
        Assert.Equal(configuration.GenericNameWords.Length, new System.Collections.Generic.HashSet<string>(configuration.GenericNameWords, StringComparer.OrdinalIgnoreCase).Count);
    }

    [Fact]
    public void EachInstance_HasItsOwnWordList()
    {
        var first = new PluginConfiguration();
        first.GenericNameWords[0] = "changed";

        Assert.Equal("ENG", new PluginConfiguration().GenericNameWords[0]);
    }

    [Fact]
    public void NoJson_CarriesTheKey()
    {
        var configuration = new PluginConfiguration { AnthropicApiKey = Key };

        // Jellyfin's API answers through System.Text.Json; [JsonIgnore] leaves the key out of every JSON, both ways.
        var json = JsonSerializer.Serialize(configuration);
        Assert.DoesNotContain(Key, json, StringComparison.Ordinal);
        Assert.DoesNotContain("AnthropicApiKey", json, StringComparison.Ordinal);
        Assert.Equal(string.Empty, JsonSerializer.Deserialize<PluginConfiguration>("{\"AnthropicApiKey\":\"" + Key + "\"}")!.AnthropicApiKey);
    }

    [Fact]
    public void TheSettingsFile_KeepsTheKey_AndEverySetting()
    {
        var serializer = new XmlFileSerializer();
        var configuration = new PluginConfiguration
        {
            AnthropicApiKey = Key,
            MonthlyCapUsd = 12.5m,
            AutoApplyMinConfidence = 0.9,
            GenericNameWords = ["ENG", "DD+"],
            CandidateScanSchedule = PluginConfiguration.ScanDaily
        };
        using var stream = new MemoryStream();
        serializer.SerializeToStream(configuration, stream);

        var read = (PluginConfiguration)serializer.DeserializeFromBytes(typeof(PluginConfiguration), stream.ToArray())!;
        Assert.Equal(Key, read.AnthropicApiKey);
        Assert.Equal(12.5m, read.MonthlyCapUsd);
        Assert.Equal(0.9, read.AutoApplyMinConfidence);
        Assert.Equal(["ENG", "DD+"], read.GenericNameWords);
        Assert.Equal("Daily", read.CandidateScanSchedule);
    }

    // 0.12.16 removed Mp4KeepOriginalUntilChecked (it did nothing): a settings file or a POST of an older version that
    // still has it loads, the rest of it kept.
    [Fact]
    public void AnOlderSettingsFile_WithTheRemovedMp4Setting_Loads()
    {
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">"
            + "<CandidateScanSchedule>Daily</CandidateScanSchedule><Mp4KeepOriginalUntilChecked>false</Mp4KeepOriginalUntilChecked><Model>claude-b</Model></PluginConfiguration>";

        var read = (PluginConfiguration)new XmlFileSerializer().DeserializeFromBytes(typeof(PluginConfiguration), System.Text.Encoding.UTF8.GetBytes(xml))!;
        var posted = JsonSerializer.Deserialize<PluginConfiguration>("{\"Mp4KeepOriginalUntilChecked\":false,\"Model\":\"claude-c\"}")!;

        Assert.Equal(("Daily", "claude-b"), (read.CandidateScanSchedule, read.Model));
        Assert.Equal("claude-c", posted.Model);
    }

    [Fact]
    public void JellyfinsOwnSave_KeepsTheStoredKey_AndTheSettingsTabsSaveSetsIt()
    {
        using var folder = new TempDirectory();
        var plugin = NewPlugin(folder.Path);
        plugin.SaveSettings(new PluginConfiguration { AnthropicApiKey = Key, Model = "claude-a" });

        // Jellyfin's POST /Plugins/{id}/Configuration: a JSON body, so no key; the stored one stays.
        var posted = JsonSerializer.Deserialize<PluginConfiguration>("{\"Model\":\"claude-b\",\"AnthropicApiKey\":\"sk-ant-other\"}")!;
        plugin.UpdateConfiguration(posted);
        Assert.Equal(Key, plugin.Configuration.AnthropicApiKey);
        Assert.Equal("claude-b", plugin.Configuration.Model);

        // The file on disk, as a restart reads it.
        var reloaded = NewPlugin(folder.Path);
        Assert.Equal(Key, reloaded.Configuration.AnthropicApiKey);
        Assert.Equal("claude-b", reloaded.Configuration.Model);

        // Only the Settings tab's save removes it.
        reloaded.SaveSettings(new PluginConfiguration());
        Assert.Equal(string.Empty, NewPlugin(folder.Path).Configuration.AnthropicApiKey);
    }

    private static Plugin NewPlugin(string folder)
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetReturnsDefault(folder);
        return new Plugin(paths.Object, new XmlFileSerializer());
    }
}
