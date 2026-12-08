using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Candidates;

/// <summary>
/// Which track names name nothing, with the default generic words: word by word, without case.
/// </summary>
public sealed class TrackNameWordsTests
{
    private static readonly TrackNameWords Defaults = new(PluginConfiguration.DefaultGenericNameWords);

    [Theory]
    // The names real releases carry.
    [InlineData("ENG - DOLBY", NameClass.Generic, null)]
    [InlineData("English", NameClass.Generic, null)]
    [InlineData("AC3 2.0", NameClass.Generic, null)]
    [InlineData("Stereo", NameClass.Generic, null)]
    [InlineData("DD 5.1", NameClass.Generic, null)]
    [InlineData("Commentary", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("Commentary with Ridley Scott", NameClass.Named, null)]
    [InlineData("Director's Commentary", NameClass.Named, null)]
    [InlineData("Descriptive Audio", NameClass.KindOnly, TrackKinds.AudioDescription)]
    [InlineData("Isolated Score", NameClass.KindOnly, TrackKinds.IsolatedScore)]
    [InlineData("Original Mono", NameClass.Named, null)]
    [InlineData("French", NameClass.Named, null)]
    // Spellings of the same.
    [InlineData("ENG-DOLBY", NameClass.Generic, null)]
    [InlineData("eng dolby digital 5.1", NameClass.Generic, null)]
    [InlineData("Dolby Digital 5.1 (English)", NameClass.Generic, null)]
    [InlineData("DTS-HD MA 7.1", NameClass.Generic, null)]
    [InlineData("TrueHD Atmos 7.1", NameClass.Generic, null)]
    [InlineData("E-AC3 5.1", NameClass.Generic, null)]
    [InlineData("DD+ 5.1", NameClass.Generic, null)]
    [InlineData("English [Stereo]", NameClass.Generic, null)]
    [InlineData("Stereo.", NameClass.Generic, null)]
    [InlineData("Audio 2", NameClass.Generic, null)]
    [InlineData("Track #3", NameClass.Generic, null)]
    [InlineData("ENG | AC3 | 2.0", NameClass.Generic, null)]
    [InlineData("commentary", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("ENG Commentary 2.0", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("Commentary 2", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("English - Commentary", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("Audio Description", NameClass.KindOnly, TrackKinds.AudioDescription)]
    [InlineData("Score", NameClass.KindOnly, TrackKinds.IsolatedScore)]
    // Codec names in full, bit rates, rates and layouts.
    [InlineData("Dolby Digital Plus 5.1", NameClass.Generic, null)]
    [InlineData("DTS-HD Master Audio 5.1", NameClass.Generic, null)]
    [InlineData("English AC3 2.0 192kbps", NameClass.Generic, null)]
    [InlineData("DD 2.0 @ 192 kbps", NameClass.Generic, null)]
    [InlineData("DD 5.1 @ 640 kbps", NameClass.Generic, null)]
    [InlineData("AAC 2.0 48kHz 128 kb/s", NameClass.Generic, null)]
    [InlineData("FLAC 2.0 24bit 96kHz", NameClass.Generic, null)]
    [InlineData("TrueHD 7.1 3.5 Mb/s", NameClass.Generic, null)]
    [InlineData("English 2.0ch", NameClass.Generic, null)]
    [InlineData("English 6ch", NameClass.Generic, null)]
    [InlineData("HE-AAC 2.0", NameClass.Generic, null)]
    [InlineData("Opus 2.0", NameClass.Generic, null)]
    [InlineData("MP3", NameClass.Generic, null)]
    [InlineData("DTS:X", NameClass.Generic, null)]
    [InlineData("DTS-ES 6.1", NameClass.Generic, null)]
    [InlineData("en", NameClass.Generic, null)]
    // Kinds in other words and languages.
    [InlineData("English AD", NameClass.KindOnly, TrackKinds.AudioDescription)]
    [InlineData("AD", NameClass.KindOnly, TrackKinds.AudioDescription)]
    [InlineData("Kommentar", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("Commentaire", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("Comentario", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("Commento", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("Commentaar", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("Commentary #1", NameClass.KindOnly, TrackKinds.Commentary)]
    [InlineData("Commentary (AC3 2.0 192 kbps)", NameClass.KindOnly, TrackKinds.Commentary)]
    // Real names.
    [InlineData("Commentary & Score", NameClass.Named, null)]
    [InlineData("Commentary: Ridley Scott", NameClass.Named, null)]
    [InlineData("Cast Commentary", NameClass.Named, null)]
    [InlineData("Director Commentary", NameClass.Named, null)]
    [InlineData("Kommentar mit Ridley Scott", NameClass.Named, null)]
    [InlineData("Commentary AD", NameClass.Named, null)]
    [InlineData("Track 2001 kbps live", NameClass.Named, null)]
    [InlineData("192", NameClass.Named, null)]
    [InlineData("German DTS 5.1", NameClass.Named, null)]
    [InlineData("Track 2001", NameClass.Named, null)]
    [InlineData("Dolby Surround EX", NameClass.Named, null)]
    // Nothing at all.
    [InlineData(null, NameClass.Empty, null)]
    [InlineData("", NameClass.Empty, null)]
    [InlineData("   ", NameClass.Empty, null)]
    [InlineData(" - ", NameClass.Empty, null)]
    [InlineData("()", NameClass.Empty, null)]
    public void Classify_WithTheDefaultWords(string? name, object expectedClass, string? kind)
    {
        var expected = (NameClass)expectedClass;
        var verdict = Defaults.Classify(name);

        Assert.Equal(expected, verdict.Class);
        Assert.Equal(kind, verdict.Kind);
        Assert.Equal(expected != NameClass.Named, verdict.LooksUnnamed);
    }

    [Fact]
    public void Classify_UsesTheSettingsWords_WithoutCase()
    {
        var custom = new TrackNameWords(["vo", " VF ", "Stereo", null, string.Empty]);

        Assert.Equal(NameClass.Generic, custom.Classify("VO stereo").Class);
        Assert.Equal(NameClass.Generic, custom.Classify("vf").Class);
        Assert.Equal(NameClass.Named, custom.Classify("English").Class);
        Assert.Equal(NameClass.KindOnly, custom.Classify("VO Commentary").Class);
    }

    [Fact]
    public void Classify_WithNoWords_StillKnowsTheFillersAndTheKinds()
    {
        var none = new TrackNameWords(null);

        Assert.Equal(NameClass.Generic, none.Classify("Audio 1").Class);
        Assert.Equal(NameClass.KindOnly, none.Classify("Commentary").Class);
        Assert.Equal(NameClass.Named, none.Classify("Stereo").Class);
    }
}
