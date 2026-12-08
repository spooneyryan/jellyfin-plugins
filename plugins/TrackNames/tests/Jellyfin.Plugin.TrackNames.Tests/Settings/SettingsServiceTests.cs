using System;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Settings;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Settings;

/// <summary>
/// The Settings tab's service: a change saves only the fields it gives, each value is checked (a 400 naming the field,
/// nothing saved), and the Anthropic API key is write-only: set, replaced and removed, never read back, logged or quoted.
/// </summary>
public sealed class SettingsServiceTests
{
    private const string Key = "sk-ant-api03-test-key-0123456789";
    private static readonly Guid Admin = new("a0000000-0000-0000-0000-000000000001");

    [Fact]
    public void Read_GivesEveryField_AndOfTheKeyOnlyWhetherOneIsSet()
    {
        var (service, store, _) = Create(new PluginConfiguration { AnthropicApiKey = Key });

        var settings = service.Read();
        Assert.True(settings.AnthropicApiKeySet);
        Assert.Equal("Commentary with {people}", settings.NamePattern);
        Assert.Equal("Weekly", settings.CandidateScanSchedule);
        Assert.Equal(8, settings.MaxSearchesPerItem);
        Assert.Equal(10m, settings.MonthlyCapUsd);
        Assert.Equal(0.85, settings.AutoApplyMinConfidence);
        Assert.Equal(store.Current.GenericNameWords, settings.GenericNameWords);
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(settings), StringComparison.Ordinal);
        Assert.DoesNotContain(typeof(TrackNamesSettingsDto).GetProperties(), p => p.Name == nameof(PluginConfiguration.AnthropicApiKey));

        Assert.False(Create(new PluginConfiguration()).Service.Read().AnthropicApiKeySet);
    }

    [Fact]
    public void TheKey_IsSet_Replaced_AndRemoved_AndNeverLogged()
    {
        var (service, store, logger) = Create(new PluginConfiguration());

        var set = service.Change(new TrackNamesSettingsChangeDto { AnthropicApiKey = "  " + Key + "  " }, Admin);
        Assert.True(set.AnthropicApiKeySet);
        Assert.Equal(Key, store.Current.AnthropicApiKey);

        var replaced = service.Change(new TrackNamesSettingsChangeDto { AnthropicApiKey = "sk-ant-second" }, Admin);
        Assert.True(replaced.AnthropicApiKeySet);
        Assert.Equal("sk-ant-second", store.Current.AnthropicApiKey);

        // A change without the key keeps it; an empty key is no key given.
        service.Change(new TrackNamesSettingsChangeDto { Model = "claude-x", AnthropicApiKey = string.Empty }, Admin);
        Assert.Equal("sk-ant-second", store.Current.AnthropicApiKey);

        var removed = service.Change(new TrackNamesSettingsChangeDto { ClearAnthropicApiKey = true }, Admin);
        Assert.False(removed.AnthropicApiKeySet);
        Assert.Equal(string.Empty, store.Current.AnthropicApiKey);

        // The log names the fields and says what happened to the key, never the key.
        Assert.Equal(
            [
                "Track Names' settings were saved by a0000000000000000000000000000001: AnthropicApiKey (set)",
                "Track Names' settings were saved by a0000000000000000000000000000001: AnthropicApiKey (replaced)",
                "Track Names' settings were saved by a0000000000000000000000000000001: Model",
                "Track Names' settings were saved by a0000000000000000000000000000001: AnthropicApiKey (removed)",
            ],
            logger.Entries.Select(e => e.Message));
        Assert.All(logger.Entries, e => Assert.DoesNotContain("sk-ant", e.Message, StringComparison.Ordinal));
        Assert.Equal(4, store.Saves);
    }

    [Fact]
    public void AChange_SavesOnlyItsFields_InTheirCanonicalForm()
    {
        var (service, store, logger) = Create(new PluginConfiguration());

        var saved = service.Change(
            new TrackNamesSettingsChangeDto
            {
                EnableContextMenu = false,
                MkvToolNixFolder = OperatingSystem.IsWindows() ? @"  C:\Tools\MKVToolNix " : "  /opt/tools/mkvtoolnix/ ",
                NamePattern = " Commentary by {people} ",
                GenericNameWords = ["eng", " ", "ENG", "DD+", "Dolby"],
                CandidateScanSchedule = "daily",
                MaxSearchesPerItem = 12,
                MonthlyCapUsd = 25.5m,
                AutoApply = true,
                AutoApplyTarget = "file",
                AutoApplyMinConfidence = 0.9
            },
            null);

        Assert.False(saved.EnableContextMenu);
        Assert.Equal(OperatingSystem.IsWindows() ? @"C:\Tools\MKVToolNix" : "/opt/tools/mkvtoolnix", store.Current.MkvToolNixFolder);
        Assert.Equal("Commentary by {people}", store.Current.NamePattern);
        Assert.Equal(["eng", "DD+", "Dolby"], store.Current.GenericNameWords);
        Assert.Equal("Daily", store.Current.CandidateScanSchedule);
        Assert.Equal(12, store.Current.MaxSearchesPerItem);
        Assert.Equal(25.5m, store.Current.MonthlyCapUsd);
        Assert.True(store.Current.AutoApply);
        Assert.Equal("File", store.Current.AutoApplyTarget);
        Assert.Equal(0.9, store.Current.AutoApplyMinConfidence);

        // Untouched: the other fields.
        Assert.True(store.Current.SetCommentaryFlag);
        Assert.Equal(PluginConfiguration.DefaultModel, store.Current.Model);
        Assert.Equal(
            "Track Names' settings were saved by an API key: EnableContextMenu, MkvToolNixFolder, NamePattern, GenericNameWords, CandidateScanSchedule, MaxSearchesPerItem, MonthlyCapUsd, AutoApply, AutoApplyTarget, AutoApplyMinConfidence",
            Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void AChangeThatChangesNothing_SavesNothing()
    {
        var (service, store, logger) = Create(new PluginConfiguration());

        service.Change(new TrackNamesSettingsChangeDto { Model = PluginConfiguration.DefaultModel, CandidateScanSchedule = "weekly", ClearAnthropicApiKey = true }, Admin);

        Assert.Equal(0, store.Saves);
        Assert.EndsWith(": nothing changed", Assert.Single(logger.Entries).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MkvToolNixFolder", "{\"MkvToolNixFolder\":\"tools\\\\mkv\"}")]
    [InlineData("MkvToolNixFolder", "{\"MkvToolNixFolder\":\"\\\\\\\\?\\\\C:\\\\Tools\"}")]
    [InlineData("NamePattern", "{\"NamePattern\":\"  \"}")]
    [InlineData("NamePattern", "{\"NamePattern\":\"Commentary\\nwith\"}")]
    [InlineData("GenericNameWords", "{\"GenericNameWords\":[\"ENG DOLBY\"]}")]
    [InlineData("CandidateScanSchedule", "{\"CandidateScanSchedule\":\"Hourly\"}")]
    [InlineData("Model", "{\"Model\":\"claude opus\"}")]
    [InlineData("Model", "{\"Model\":\"\"}")]
    [InlineData("MaxSearchesPerItem", "{\"MaxSearchesPerItem\":0}")]
    [InlineData("MaxSearchesPerItem", "{\"MaxSearchesPerItem\":21}")]
    [InlineData("MonthlyCapUsd", "{\"MonthlyCapUsd\":-1}")]
    [InlineData("MonthlyCapUsd", "{\"MonthlyCapUsd\":1000.01}")]
    [InlineData("MonthlyCapUsd", "{\"MonthlyCapUsd\":1.005}")]
    [InlineData("AutoApplyTarget", "{\"AutoApplyTarget\":\"Both\"}")]
    [InlineData("AutoApplyMinConfidence", "{\"AutoApplyMinConfidence\":1.5}")]
    [InlineData("AutoApplyMinConfidence", "{\"AutoApplyMinConfidence\":-0.1}")]
    [InlineData("AutoApplyMinConfidence", "{\"AutoApplyMinConfidence\":0.49}")]
    [InlineData("MkvToolNixFolder", "{\"MkvToolNixFolder\":\"//?/C:/Tools\"}")]
    [InlineData("MkvToolNixFolder", "{\"MkvToolNixFolder\":\"\\\\\\\\server\\\\share\"}")]
    [InlineData("AnthropicApiKey", "{\"AnthropicApiKey\":\"sk-ant one\"}")]
    [InlineData("ClearAnthropicApiKey", "{\"AnthropicApiKey\":\"sk-ant-x\",\"ClearAnthropicApiKey\":true}")]
    public void AValueTheSettingsCantTake_IsA400NamingTheField_AndNothingIsSaved(string field, string json)
    {
        var (service, store, logger) = Create(new PluginConfiguration { AnthropicApiKey = Key });
        var change = JsonSerializer.Deserialize<TrackNamesSettingsChangeDto>(json)!;

        var error = Assert.Throws<PluginException>(() => service.Change(change, Admin));

        Assert.Equal(PluginErrorKind.Invalid, error.Kind);
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-ant", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, store.Saves);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void TooManyWords_OrALongKey_AreRefused()
    {
        var (service, _, _) = Create(new PluginConfiguration());

        var words = Enumerable.Range(0, SettingsRules.MaxWords + 1).Select(i => "w" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.Contains("GenericNameWords", Assert.Throws<PluginException>(() => service.Change(new TrackNamesSettingsChangeDto { GenericNameWords = words }, Admin)).Message, StringComparison.Ordinal);
        var key = new string('k', SettingsRules.MaxApiKeyLength + 1);
        var error = Assert.Throws<PluginException>(() => service.Change(new TrackNamesSettingsChangeDto { AnthropicApiKey = key }, Admin));
        Assert.DoesNotContain(key[..20], error.Message, StringComparison.Ordinal);

        // The edges are taken.
        service.Change(new TrackNamesSettingsChangeDto { MaxSearchesPerItem = 20, MonthlyCapUsd = 1000m, AutoApplyMinConfidence = 1, MkvToolNixFolder = string.Empty }, Admin);
        service.Change(new TrackNamesSettingsChangeDto { MaxSearchesPerItem = 1, MonthlyCapUsd = 0m, AutoApplyMinConfidence = 0.5 }, Admin);
    }

    private static (SettingsService Service, FakeConfiguration Store, ListLogger<SettingsService> Logger) Create(PluginConfiguration configuration)
    {
        var store = new FakeConfiguration(configuration);
        var logger = new ListLogger<SettingsService>();
        return (new SettingsService(store, logger), store, logger);
    }

    private sealed class FakeConfiguration(PluginConfiguration current) : IPluginConfigurationProvider
    {
        public PluginConfiguration Current { get; private set; } = current;

        public int Saves { get; private set; }

        public PluginConfiguration GetConfiguration() => Current;

        public void Save(PluginConfiguration configuration)
        {
            Current = configuration;
            Saves++;
        }
    }
}
