using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Kit.TestSupport.PluginIdentity;
using Jellyfin.Plugin.TagCloud.Clouds;
using Xunit;

namespace Jellyfin.Plugin.TagCloud.Tests.Web;

/// <summary>
/// The look's names, defaults and ranges are written twice, in Clouds/CloudLook.cs (what the server keeps) and in
/// Web/js/38-look.js (what the settings panel offers): they must say the same, or a saved cloud loses a choice.
/// </summary>
public sealed partial class LookParityTests
{
    private static readonly string Script = File.ReadAllText(Path.Combine(
        PluginIdentityChecks.FindRepositoryRoot(), "plugins", "TagCloud", "Jellyfin.Plugin.TagCloud", "Web", "js", "38-look.js"));

    public static TheoryData<string, string[]> Lists => new()
    {
        { "TC_ARRANGEMENTS", CloudLook.Arrangements },
        { "TC_ORDERS", CloudLook.Orders },
        { "TC_SHAPES", CloudLook.Shapes },
        { "TC_TEXT_CASES", CloudLook.TextCases },
        { "TC_FONTS", CloudLook.Fonts },
        { "TC_SCALES", CloudLook.Scales },
        { "TC_PALETTES", CloudLook.Palettes },
        { "TC_COLOR_BYS", CloudLook.ColorBys },
        { "TC_BACKGROUNDS", CloudLook.Backgrounds }
    };

    [Theory]
    [MemberData(nameof(Lists))]
    public void EveryList_HasTheSameNames_InTheSameOrder(string name, string[] names)
    {
        Assert.Equal(names, ValueRegex().Matches(Block(name, '[', ']')).Select(m => m.Groups[1].Value));
    }

    [Fact]
    public void TheDefaults_AreTheSame()
    {
        var defaults = Entries(Block("TC_LOOK_DEFAULTS", '{', '}'));
        var look = new CloudLook();
        var expected = typeof(CloudLook).GetProperties()
            .Where(p => p.Name != nameof(CloudLook.Extra))
            .ToDictionary(p => p.Name, p => Convert.ToString(p.GetValue(look), CultureInfo.InvariantCulture)!, StringComparer.Ordinal);

        Assert.Equal(expected.OrderBy(e => e.Key, StringComparer.Ordinal), defaults.OrderBy(e => e.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void TheRanges_AreTheSame()
    {
        var ranges = RangeRegex().Matches(Block("TC_LOOK_RANGES", '{', '}'))
            .ToDictionary(m => m.Groups[1].Value, m => (Min: double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), Max: double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)), StringComparer.Ordinal);

        Assert.Equal(5, ranges.Count);
        Assert.Equal(CloudLook.SizeMixingRange, ranges[nameof(CloudLook.SizeMixing)]);
        Assert.Equal(CloudLook.SpacingRange, ranges[nameof(CloudLook.WordSpacing)]);
        Assert.Equal(CloudLook.SpacingRange, ranges[nameof(CloudLook.LineSpacing)]);
        Assert.Equal(CloudLook.MinFontSizeRange, ranges[nameof(CloudLook.MinFontSize)]);
        Assert.Equal(CloudLook.MaxFontSizeRange, ranges[nameof(CloudLook.MaxFontSize)]);
        Assert.Contains("const TC_WORD_STEP = " + Configuration.PluginConfiguration.WordStep + ";", Script, StringComparison.Ordinal);
    }

    // The text of "const <name> = Object.freeze(" up to its matching close.
    private static string Block(string name, char open, char close)
    {
        var start = Script.IndexOf("const " + name + " = Object.freeze(" + open, StringComparison.Ordinal);
        Assert.True(start >= 0, name + " is in 38-look.js");
        var at = Script.IndexOf(open, start);
        var depth = 0;
        for (var i = at; i < Script.Length; i++)
        {
            depth += Script[i] == open ? 1 : Script[i] == close ? -1 : 0;
            if (depth == 0)
            {
                return Script[(at + 1)..i];
            }
        }

        throw new InvalidOperationException(name + " isn't closed.");
    }

    private static Dictionary<string, string> Entries(string block)
        => EntryRegex().Matches(block).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim('\''), StringComparer.Ordinal);

    [GeneratedRegex(@"value: '([A-Za-z]+)'")]
    private static partial Regex ValueRegex();

    [GeneratedRegex(@"(\w+): ('[^']*'|-?[0-9.]+)")]
    private static partial Regex EntryRegex();

    [GeneratedRegex(@"(\w+): Object\.freeze\(\{ min: ([0-9.]+), max: ([0-9.]+) \}\)")]
    private static partial Regex RangeRegex();
}
