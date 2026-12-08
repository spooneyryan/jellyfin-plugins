using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Settings;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Settings;

/// <summary>
/// The settings' rules: the MKVToolNix folder's spellings, and that no setting is lost on the way. Every setting is copied
/// (<see cref="SettingsRules.Copy"/>), compared (<see cref="SettingsRules.ChangedFields"/>), shown and changed through
/// both DTOs, and saved alone, one at a time, starting from settings that are not the defaults.
/// </summary>
public sealed class SettingsRulesTests
{
    private static readonly Func<string, bool> NoNetworkDrive = _ => false;

    /// <summary>Gets every setting: the public settable properties <see cref="PluginConfiguration"/> declares.</summary>
    internal static IReadOnlyList<PropertyInfo> Settings { get; } = typeof(PluginConfiguration)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Where(p => p.SetMethod is { IsPublic: true })
        .ToList();

    /// <summary>Gets settings that are valid and none of them the default.</summary>
    internal static PluginConfiguration NonDefault => new()
    {
        EnableContextMenu = false,
        MkvToolNixFolder = OperatingSystem.IsWindows() ? @"C:\Tools\MKVToolNix" : "/opt/tools/mkvtoolnix",
        SetCommentaryFlag = false,
        NamePattern = "Commentary by {people}",
        GenericNameWords = ["eng", "dts"],
        CandidateScanSchedule = PluginConfiguration.ScanDaily,
        AnthropicApiKey = "sk-ant-test-key-0001",
        Model = "claude-x-1",
        MaxSearchesPerItem = 3,
        MonthlyCapUsd = 25.5m,
        AutoApply = true,
        AutoApplyTarget = PluginConfiguration.TargetFile,
        AutoApplyMinConfidence = 0.9,
        EnableWebUi = false,
        ReportWebAnchorProblems = false
    };

    /// <summary>Gets other valid settings, each different from <see cref="NonDefault"/>'s.</summary>
    internal static PluginConfiguration Other => new()
    {
        EnableContextMenu = true,
        MkvToolNixFolder = OperatingSystem.IsWindows() ? @"C:\Other\MKVToolNix" : "/opt/other/mkvtoolnix",
        SetCommentaryFlag = true,
        NamePattern = "Commentary: {people}",
        GenericNameWords = ["aac"],
        CandidateScanSchedule = PluginConfiguration.ScanManual,
        AnthropicApiKey = "sk-ant-test-key-0002",
        Model = "claude-y-2",
        MaxSearchesPerItem = 4,
        MonthlyCapUsd = 7.25m,
        AutoApply = false,
        AutoApplyTarget = PluginConfiguration.TargetJellyfin,
        AutoApplyMinConfidence = 0.7,
        EnableWebUi = true,
        ReportWebAnchorProblems = true
    };

    [Theory]
    [InlineData(@"//?/C:/Tools")]
    [InlineData(@"//./pipe/x")]
    [InlineData(@"/\?\C:\Tools")]
    [InlineData(@"\\?\C:\Tools")]
    [InlineData(@"\\.\C:\Tools")]
    [InlineData(@"\??\C:\Tools")]
    [InlineData(@"/??/C:/Tools")]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\server\share\MKVToolNix")]
    [InlineData(@"//server/share/MKVToolNix")]
    [InlineData(@"tools\mkv")]
    [InlineData(@"C:tools")]
    [InlineData(@"\Tools")]
    [InlineData(@"/Tools")]
    [InlineData(@"C:")]
    [InlineData(@"1:\Tools")]
    [InlineData(@"C:\Tools\a:b")]
    [InlineData(@"C:\Tools\*")]
    [InlineData(@"C:\Tools?")]
    [InlineData("C:\\Tools\\\"x\"")]
    [InlineData("C:\\Tools\nD:\\Other")]
    public void OnWindows_AFolderThatIsntALocalDrivePath_IsRefused(string value)
    {
        var problem = SettingsRules.Folder(value, out var folder, NoNetworkDrive, windows: true);

        Assert.NotNull(problem);
        Assert.StartsWith("MkvToolNixFolder must be", problem, StringComparison.Ordinal);
        Assert.DoesNotContain(value.Length > 3 ? value : "never quoted", problem, StringComparison.Ordinal);
        Assert.Equal(string.Empty, folder);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData(@"C:\Program Files\MKVToolNix", @"C:\Program Files\MKVToolNix")]
    [InlineData(@"  C:/Tools/MKV/ ", @"C:\Tools\MKV")]
    [InlineData(@"c:\tools\\", @"c:\tools")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"C:/", @"C:\")]
    public void OnWindows_ALocalDrivePath_IsSavedWithBackslashes(string value, string saved)
    {
        Assert.Null(SettingsRules.Folder(value, out var folder, NoNetworkDrive, windows: true));
        Assert.Equal(saved, folder);
    }

    [Fact]
    public void OnWindows_AMappedNetworkDrive_IsRefused_AndADriveWindowsCantDescribe_IsNot()
    {
        var asked = new List<string>();
        bool Mapped(string root)
        {
            asked.Add(root);
            return root == @"Q:\";
        }

        Assert.NotNull(SettingsRules.Folder(@"Q:/Tools", out _, Mapped, windows: true));
        Assert.Null(SettingsRules.Folder(@"C:\Tools", out _, Mapped, windows: true));
        Assert.Equal([@"Q:\", @"C:\"], asked);

        // A drive Windows can't describe (not there, not ready) isn't a network drive; MKVToolNix is looked for there later.
        Assert.Null(SettingsRules.Folder(@"R:\Tools", out var folder, _ => throw new IOException("not ready"), windows: true));
        Assert.Equal(@"R:\Tools", folder);
    }

    [Theory]
    [InlineData("tools/mkv")]
    [InlineData("//server/share")]
    [InlineData(@"C:\Tools")]
    [InlineData(@"/usr/bin\x")]
    public void Elsewhere_AFolderThatIsntAPathFromTheRoot_IsRefused(string value)
    {
        var problem = SettingsRules.Folder(value, out var folder, NoNetworkDrive, windows: false);

        // The refusal's example is a folder of the server's own system.
        Assert.Equal("MkvToolNixFolder must be empty, to find MKVToolNix, or a full folder path on a local disk such as /usr/bin: not a network mount or a relative path.", problem);
        Assert.Equal(string.Empty, folder);
    }

    [Fact]
    public void OnWindows_TheRefusalsExample_IsAWindowsFolder()
        => Assert.Contains(@"such as C:\Program Files\MKVToolNix", SettingsRules.Folder("tools", out _, NoNetworkDrive, windows: true), StringComparison.Ordinal);

    [Fact]
    public void Elsewhere_AFolderInANetworkMount_IsRefused_AndOneWhoseMountCantBeTold_IsNot()
    {
        var asked = new List<string>();
        bool OnNas(string folder)
        {
            asked.Add(folder);
            return folder.StartsWith("/mnt/nas/", StringComparison.Ordinal);
        }

        Assert.NotNull(SettingsRules.Folder("/mnt/nas/mkvtoolnix/", out _, OnNas, windows: false));
        Assert.Null(SettingsRules.Folder("/usr/local/bin", out _, OnNas, windows: false));
        Assert.Equal(["/mnt/nas/mkvtoolnix", "/usr/local/bin"], asked);

        // A mount Linux can't describe isn't refused here (MKVToolNix is looked for there later, its version checked).
        Assert.Null(SettingsRules.Folder("/opt/mkvtoolnix", out var folder, _ => throw new IOException("no list"), windows: false));
        Assert.Equal("/opt/mkvtoolnix", folder);
    }

    [Theory]
    [InlineData("/usr/bin", "/usr/bin")]
    [InlineData(" /opt/mkvtoolnix/ ", "/opt/mkvtoolnix")]
    [InlineData("/", "/")]
    public void Elsewhere_APathFromTheRoot_IsSaved(string value, string saved)
    {
        Assert.Null(SettingsRules.Folder(value, out var folder, NoNetworkDrive, windows: false));
        Assert.Equal(saved, folder);
    }

    [Fact]
    public void ANullFolder_IsRefused()
        => Assert.NotNull(SettingsRules.Folder(null, out _, NoNetworkDrive, windows: true));

    [Fact]
    public void TheTestsSettings_DifferFromTheDefaults_AndFromEachOther_InEverySetting()
    {
        // A setting added to PluginConfiguration fails here until these tests give it values, so the tests below cover it.
        Assert.Equal(15, Settings.Count);
        var defaults = new PluginConfiguration();
        foreach (var setting in Settings)
        {
            Assert.False(Same(setting.GetValue(defaults), setting.GetValue(NonDefault)), setting.Name + ": NonDefault is the default");
            Assert.False(Same(setting.GetValue(NonDefault), setting.GetValue(Other)), setting.Name + ": Other is NonDefault");
        }
    }

    [Fact]
    public void Copy_CopiesEverySetting()
    {
        foreach (var source in new[] { NonDefault, Other })
        {
            var copy = SettingsRules.Copy(source);
            foreach (var setting in Settings)
            {
                Assert.True(Same(setting.GetValue(source), setting.GetValue(copy)), setting.Name);
            }

            Assert.NotSame(source.GenericNameWords, copy.GenericNameWords);
        }
    }

    [Fact]
    public void ChangedFields_NamesEverySetting_ThatDiffers_AndOnlyIt()
    {
        foreach (var setting in Settings)
        {
            var changed = With(NonDefault, setting, Other);

            var field = Assert.Single(SettingsRules.ChangedFields(NonDefault, changed));
            Assert.StartsWith(setting.Name, field, StringComparison.Ordinal);
        }

        Assert.Empty(SettingsRules.ChangedFields(NonDefault, NonDefault));
    }

    [Fact]
    public void BothDtos_CarryEverySetting_TheKeyOnlyAsWhetherOneIsSet()
    {
        // The read: every setting by name, the key as AnthropicApiKeySet; the change: every setting, and ClearAnthropicApiKey.
        Assert.Equal(
            Settings.Select(p => p.Name == nameof(PluginConfiguration.AnthropicApiKey) ? nameof(TrackNamesSettingsDto.AnthropicApiKeySet) : p.Name),
            typeof(TrackNamesSettingsDto).GetProperties().Select(p => p.Name));
        Assert.Equal(
            Settings.Select(p => p.Name).Append(nameof(TrackNamesSettingsChangeDto.ClearAnthropicApiKey)).Order(StringComparer.Ordinal),
            typeof(TrackNamesSettingsChangeDto).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal));

        // The read shows each setting: one changed setting changes the one DTO property it is shown as.
        var before = SettingsService.ToDto(NonDefault);
        foreach (var setting in Settings)
        {
            var after = SettingsService.ToDto(With(NonDefault, setting, Other));
            var differ = typeof(TrackNamesSettingsDto).GetProperties()
                .Where(p => !Same(p.GetValue(before), p.GetValue(after)))
                .Select(p => p.Name);
            string[] shownAs = setting.Name == nameof(PluginConfiguration.AnthropicApiKey) ? [] : [setting.Name];
            Assert.Equal(shownAs, differ);
        }
    }

    [Fact]
    public void TheSettingsTab_SavesEverySettingAlone_FromSettingsThatArentTheDefaults()
    {
        foreach (var setting in Settings)
        {
            var store = new Store(NonDefault);
            var logger = new ListLogger<SettingsService>();
            var change = new TrackNamesSettingsChangeDto();
            typeof(TrackNamesSettingsChangeDto).GetProperty(setting.Name)!.SetValue(change, setting.GetValue(Other));

            new SettingsService(store, logger).Change(change, null);

            Assert.Equal(1, store.Saves);
            foreach (var other in Settings)
            {
                var expected = other == setting ? Other : NonDefault;
                Assert.True(Same(other.GetValue(expected), other.GetValue(store.Current)), setting.Name + " changed " + other.Name);
            }

            var line = Assert.Single(logger.Entries).Message;
            Assert.StartsWith("Track Names' settings were saved by an API key: " + setting.Name, line, StringComparison.Ordinal);
            Assert.DoesNotContain("sk-ant", line, StringComparison.Ordinal);
        }
    }

    /// <summary>Gets a copy of <paramref name="source"/> with one setting taken from <paramref name="from"/>.</summary>
    internal static PluginConfiguration With(PluginConfiguration source, PropertyInfo setting, PluginConfiguration from)
    {
        var copy = SettingsRules.Copy(source);
        setting.SetValue(copy, setting.GetValue(from));
        return copy;
    }

    /// <summary>Gets whether two setting values are the same; lists by their items.</summary>
    internal static bool Same(object? a, object? b)
        => a is IEnumerable left and not string && b is IEnumerable right and not string
            ? left.Cast<object?>().SequenceEqual(right.Cast<object?>())
            : Equals(a, b);

    private sealed class Store(PluginConfiguration current) : IPluginConfigurationProvider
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
