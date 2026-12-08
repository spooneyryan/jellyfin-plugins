using System;
using Jellyfin.Plugin.TrackNames.Overrides;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Overrides;

/// <summary>The checks on a name and a kind: 1 to 120 characters after trimming, one line, no control
/// characters, no path separators; empty is no change.</summary>
public sealed class TrackNameRulesTests
{
    [Theory]
    [InlineData("Commentary with Ridley Scott", "Commentary with Ridley Scott")]
    [InlineData("  Commentary  ", "Commentary")]
    [InlineData("Kommentar mit Ridley Scott – „Gladiator“", "Kommentar mit Ridley Scott – „Gladiator“")]
    [InlineData("監督によるコメンタリー 🎬", "監督によるコメンタリー 🎬")]
    [InlineData("Commentary: \"Director's\" cut (2000)", "Commentary: \"Director's\" cut (2000)")]
    public void AName_IsTakenTrimmed(string name, string expected)
    {
        Assert.Null(TrackNameRules.CheckName(name, out var trimmed));
        Assert.Equal(expected, trimmed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void AnEmptyName_IsNoChange(string? name)
    {
        Assert.Null(TrackNameRules.CheckName(name, out var trimmed));
        Assert.Null(trimmed);
    }

    [Fact]
    public void TheLength_Is120Characters_CountedAsCodePoints_AfterTrimming()
    {
        Assert.Null(TrackNameRules.CheckName(" " + new string('a', 120) + " ", out _));
        Assert.Contains("120", TrackNameRules.CheckName(new string('a', 121), out var trimmed), StringComparison.Ordinal);
        Assert.Null(trimmed);
        Assert.Null(TrackNameRules.CheckName(string.Concat(System.Linq.Enumerable.Repeat("🎬", 120)), out _));
        Assert.NotNull(TrackNameRules.CheckName(string.Concat(System.Linq.Enumerable.Repeat("🎬", 121)), out _));
    }

    [Theory]
    [InlineData("Line one\nline two")]
    [InlineData("Line one\r\nline two")]
    [InlineData("Tab\tinside")]
    [InlineData("Null\0inside")]
    [InlineData("Bell\u0007")]
    [InlineData("Next\u0085line")]
    [InlineData("Line\u2028separator")]
    [InlineData("Paragraph\u2029separator")]
    public void OneLine_WithoutControlCharacters(string name)
    {
        Assert.Contains("one line", TrackNameRules.CheckName(name, out var trimmed), StringComparison.Ordinal);
        Assert.Null(trimmed);
    }

    [Theory]
    [InlineData("AC/DC")]
    [InlineData(@"..\..\evil")]
    [InlineData("/etc/passwd")]
    public void NoPathSeparators(string name)
    {
        Assert.Contains("/", TrackNameRules.CheckName(name, out _), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("​")]
    [InlineData("​​⁠")]
    [InlineData("́")]
    [InlineData("­")]
    public void AName_WithNothingVisible_IsRefused(string name)
    {
        Assert.Contains("at least one letter", TrackNameRules.CheckName(name, out var trimmed), StringComparison.Ordinal);
        Assert.Null(trimmed);
    }

    [Theory]
    [InlineData("Commentary‮")]
    [InlineData("‪Commentary")]
    [InlineData("⁦Commentary⁩")]
    [InlineData("Comm⁧entary")]
    public void TextDirectionControls_AreRefused(string name)
    {
        Assert.Contains("text-direction", TrackNameRules.CheckName(name, out _), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("é")]
    [InlineData("-")]
    [InlineData("— 2 —")]
    [InlineData("פרשנות")]
    public void AName_WithSomethingVisible_IsTaken(string name)
    {
        Assert.Null(TrackNameRules.CheckName(name, out var trimmed));
        Assert.Equal(name, trimmed);
    }

    [Fact]
    public void ALoneSurrogate_IsNotText()
    {
        Assert.Equal("A name must be text.", TrackNameRules.CheckName("Bad \uD800 half", out _));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("commentary", "commentary")]
    [InlineData(" Commentary ", "commentary")]
    [InlineData("AUDIO-DESCRIPTION", "audio-description")]
    [InlineData("isolated-score", "isolated-score")]
    public void AKind_IsOneOfThree(string? kind, string? expected)
    {
        Assert.Null(TrackNameRules.CheckKind(kind, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void AnotherKind_IsRefused()
    {
        Assert.Contains("commentary, audio-description, isolated-score", TrackNameRules.CheckKind("main", out _), StringComparison.Ordinal);
    }
}
