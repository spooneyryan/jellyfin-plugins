using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Serialization;
using Jellyfin.Plugin.Bookmarks.Clips;
using Jellyfin.Plugin.Bookmarks.Configuration;
using Jellyfin.Plugin.Bookmarks.Model;
using Xunit;

namespace Jellyfin.Plugin.Bookmarks.Tests.Web;

/// <summary>
/// The settings: every setting but the developer ones is on the settings page, each
/// survives the server's XML (the settings round trip on the server's side; <c>Web/configpage.test.mjs</c> has the page's),
/// and the defaults are the documented ones.
/// </summary>
public sealed partial class SettingsTests
{
    // The developer demos and clock (a build with IncludeKitDemos only): never on the page.
    private static readonly string[] DeveloperOnly =
    [
#if KIT_DEMOS
        nameof(PluginConfiguration.EnablePageDemo), nameof(PluginConfiguration.EnableDemoPageB), nameof(PluginConfiguration.EnableIdentityDemo),
        nameof(PluginConfiguration.EnableUserDataDemo), nameof(PluginConfiguration.EnableLibraryChangeDemo), nameof(PluginConfiguration.EnableLibraryDemo),
        nameof(PluginConfiguration.DeveloperClockOffsetDays)
#endif
    ];

    private static readonly PropertyInfo[] Settings = typeof(PluginConfiguration)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.DeclaringType == typeof(PluginConfiguration) && p.CanWrite)
        .ToArray();

    [Fact]
    public void EverySetting_IsOnTheSettingsPage_ButTheDeveloperOnes()
    {
        var page = ReadPage();
        var form = FormPattern().Match(page);
        Assert.True(form.Success);
        var fields = FieldPattern().Matches(form.Groups["form"].Value).Select(m => m.Groups["id"].Value).ToHashSet(StringComparer.Ordinal);

        var expected = Settings.Select(p => p.Name).Except(DeveloperOnly).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, fields.Order(StringComparer.Ordinal));
        Assert.All(DeveloperOnly, name => Assert.DoesNotContain("id=\"" + name + "\"", page, StringComparison.Ordinal));

        // Each field is named after its setting (the label's for, the page script's id lookup).
        Assert.All(expected, name => Assert.Matches("id=\"" + name + "\" name=\"" + name + "\"", page));
    }

    [Fact]
    public void ThePlayerButtonsAndClipNames_AreDescribedAsTheyAreNow()
    {
        // The player has six buttons (40-player.js' PLAYER_BUTTONS), and a new clip's file name never takes the note.
        var page = ReadPage();
        Assert.DoesNotContain("three buttons", page, StringComparison.Ordinal);
        Assert.Contains("bookmark this moment, mark a range, set the end, this video's bookmarks, and back or forward one frame.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("has the start of its note in its file name", page, StringComparison.Ordinal);
        Assert.Equal(6, Regex.Matches(File.ReadAllText(Path.Combine(Jellyfin.Plugin.Kit.TestSupport.PluginIdentity.PluginIdentityChecks.FindRepositoryRoot(), "plugins", "Bookmarks", "Jellyfin.Plugin.Bookmarks", "Web", "js", "40-player.js")), "\\{ className: 'btn(Bookmark|Frame)").Count);
    }

    [Fact]
    public void EverySetting_SurvivesTheServersXml_WithValuesThatArentItsDefaults()
    {
        // Jellyfin keeps plugin settings with System.Xml.Serialization (its MyXmlSerializer), so a property it can't write or
        // read back would be lost at every save.
        var changed = new PluginConfiguration
        {
            EnableWebUi = false, RegisterPluginPages = false, PageHostMode = "Auto", ShowFallbackNav = false, ReportWebAnchorProblems = false,
#if KIT_DEMOS
            EnablePageDemo = true, EnableDemoPageB = false, EnableIdentityDemo = true, EnableUserDataDemo = true, EnableLibraryChangeDemo = true,
            EnableLibraryDemo = true, DeveloperClockOffsetDays = 3,
#endif
            DetachedRetentionDays = 120, SnapshotsToKeep = 14, DeletedUserPolicy = "Delete",
            EnableBookmarksPage = false, EnableClipsPage = false, BookmarkNowShortcut = "Ctrl+Alt+K", ShowPlayerButtons = false, AskForNameDefault = true, SuggestChapterNames = false,
            ShowJellyfinEnhancedBanner = false, EnableClips = false, AdminsCanManageAllClips = false, ClipOutputPath = @"E:\Jellyfin Clips", OrganizeClipsByUser = false, GiveClipsVideoArtwork = false,
            UseClipFirstFrameAsThumbnail = false, DefaultClipMode = BookmarkClipMode.Fast, MaxClipDurationSeconds = 900, MaxConcurrentClips = 2, CleanUpPartialFilesOnStartup = false,
            MissingClipRetentionDays = 7, MinFreeSpaceMegabytes = 4096, VideoPreset = "slow", VideoCrf = 18, MaxVideoHeight = 1080, AudioBitrateKbps = 256,
            AudioChannels = 6
        };
        var defaults = new PluginConfiguration();
        Assert.All(Settings, p => Assert.False(Equals(p.GetValue(changed), p.GetValue(defaults)), p.Name + " is set to a value other than its default"));

        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var buffer = new MemoryStream();
        serializer.Serialize(buffer, changed);
        buffer.Position = 0;
        var read = (PluginConfiguration)serializer.Deserialize(buffer)!;

        Assert.All(Settings, p => Assert.Equal(p.GetValue(changed), p.GetValue(read)));
    }

    [Fact]
    public void ASettingsFileWithTheDevelopersDemoSettings_Loads_AndKeepsEveryOtherSetting()
    {
        // A file saved by a build with the developer demos holds their elements. A build without them skips those and
        // reads the rest.
        var xml = "<?xml version=\"1.0\"?><PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">"
            + "<EnableWebUi>false</EnableWebUi>"
            + "<EnablePageDemo>true</EnablePageDemo><EnableDemoPageB>false</EnableDemoPageB><EnableIdentityDemo>true</EnableIdentityDemo>"
            + "<EnableUserDataDemo>true</EnableUserDataDemo><EnableLibraryChangeDemo>true</EnableLibraryChangeDemo><EnableLibraryDemo>true</EnableLibraryDemo>"
            + "<DetachedRetentionDays>120</DetachedRetentionDays><SnapshotsToKeep>14</SnapshotsToKeep>"
            + "<DeveloperClockOffsetDays>3</DeveloperClockOffsetDays>"
            + "<DeletedUserPolicy>Delete</DeletedUserPolicy><ClipOutputPath>E:\\Jellyfin Clips</ClipOutputPath><MaxVideoHeight>1080</MaxVideoHeight>"
            + "</PluginConfiguration>";
        using var reader = new StringReader(xml);

        var read = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader)!;

        Assert.Equal((false, 120, 14, "Delete", @"E:\Jellyfin Clips", 1080), (read.EnableWebUi, read.DetachedRetentionDays, read.SnapshotsToKeep, read.DeletedUserPolicy, read.ClipOutputPath, read.MaxVideoHeight));
#if KIT_DEMOS
        Assert.Equal((true, false, 3), (read.EnablePageDemo, read.EnableDemoPageB, read.DeveloperClockOffsetDays));
#else
        Assert.DoesNotContain(typeof(PluginConfiguration).GetProperties(), p => p.Name.Contains("Demo", StringComparison.Ordinal) || p.Name.StartsWith("Developer", StringComparison.Ordinal));
#endif
    }

    [Theory]
    [InlineData(36_501, 36_500)]
    [InlineData(1_000_000, 36_500)]
    [InlineData(int.MaxValue, 36_500)]
    [InlineData(-5, 0)]
    [InlineData(36_500, 36_500)]
    [InlineData(0, 0)]
    public void MissingClipRetentionDays_IsStoredWithinTheFieldsRange_SetOrReadFromTheServersXml(int stored, int expected)
    {
        // Found in testing: the server kept a value above 36500 (only the page's field had max="36500"), and the page
        // loading it then failed the browser's own check when the admin saved anything else. The setting clamps it,
        // also when Jellyfin reads it from an older file or another client set it.
        Assert.Equal(expected, new PluginConfiguration { MissingClipRetentionDays = stored }.MissingClipRetentionDays);

        var xml = "<?xml version=\"1.0\"?><PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">"
            + "<MissingClipRetentionDays>" + stored.ToString(System.Globalization.CultureInfo.InvariantCulture) + "</MissingClipRetentionDays></PluginConfiguration>";
        using var reader = new StringReader(xml);
        var read = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader)!;
        Assert.Equal(expected, read.MissingClipRetentionDays);
        Assert.Equal(36_500, MissingClipSweep.MaxRetentionDays);
    }

    [Theory]
    [InlineData("DetachedRetentionDays", 9_999_999, 36_500)]
    [InlineData("DetachedRetentionDays", -1, 0)]
    [InlineData("SnapshotsToKeep", 100_000, 365)]
    [InlineData("SnapshotsToKeep", -3, 0)]
    [InlineData("MaxClipDurationSeconds", -1, 0)]
    [InlineData("MinFreeSpaceMegabytes", -1, 0)]
    [InlineData("MaxVideoHeight", -720, 0)]
    public void ANumberOutsideItsRange_IsStoredAsTheNearestOneItTakes_FromTheServersXmlToo(string name, int stored, int expected)
    {
        // A hand-edited file or another client skips the page's min and max: a retention of 9999999 days made the daily
        // retention step throw every night (UtcNow minus that many days is before year 1).
        var property = typeof(PluginConfiguration).GetProperty(name)!;
        var set = new PluginConfiguration();
        property.SetValue(set, stored);
        Assert.Equal(expected, property.GetValue(set));

        var xml = "<?xml version=\"1.0\"?><PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">"
            + "<" + name + ">" + stored.ToString(System.Globalization.CultureInfo.InvariantCulture) + "</" + name + "></PluginConfiguration>";
        using var reader = new StringReader(xml);
        var read = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader)!;
        Assert.Equal(expected, property.GetValue(read));
    }

    [Fact]
    public void TheDefaults_AreTheDocumentedOnes()
    {
        var defaults = new PluginConfiguration();

        Assert.True(defaults.EnableWebUi);
        Assert.True(defaults.RegisterPluginPages);
        Assert.Equal("FallbackOnly", defaults.PageHostMode);
        Assert.True(defaults.ShowFallbackNav);
        Assert.True(defaults.ReportWebAnchorProblems);
        Assert.Equal(7, defaults.SnapshotsToKeep);
        Assert.Equal(0, defaults.DetachedRetentionDays);
        Assert.Equal("KeepAsOrphan", defaults.DeletedUserPolicy);
        Assert.True(defaults.ShowJellyfinEnhancedBanner);
        Assert.True(defaults.EnableBookmarksPage);
        Assert.True(defaults.EnableClipsPage);
        Assert.Equal("Shift+B", defaults.BookmarkNowShortcut);
        Assert.True(defaults.ShowPlayerButtons);
        Assert.False(defaults.AskForNameDefault);
        Assert.True(defaults.SuggestChapterNames);
        Assert.Equal(2048, defaults.MinFreeSpaceMegabytes);
        Assert.True(defaults.CleanUpPartialFilesOnStartup);
        Assert.Equal(30, defaults.MissingClipRetentionDays);
        Assert.True(defaults.AdminsCanManageAllClips);
        Assert.Equal(string.Empty, defaults.ClipOutputPath);
        Assert.True(defaults.OrganizeClipsByUser);
        Assert.True(defaults.GiveClipsVideoArtwork);
        Assert.True(defaults.UseClipFirstFrameAsThumbnail);
#if KIT_DEMOS
        Assert.False(defaults.EnablePageDemo || defaults.EnableIdentityDemo || defaults.EnableUserDataDemo || defaults.EnableLibraryChangeDemo || defaults.EnableLibraryDemo);
#endif
    }

    private static string ReadPage()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Bookmarks.Configuration.configPage.html")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"<form id=""BookmarksConfigForm""[^>]*>(?<form>[\s\S]*?)</form>", RegexOptions.CultureInvariant)]
    private static partial Regex FormPattern();

    [GeneratedRegex(@"<(?:input|select)[^>]* id=""(?<id>[A-Za-z]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex FieldPattern();
}
