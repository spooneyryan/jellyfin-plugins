using System.Linq;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Tracks;
using Xunit;
using static Jellyfin.Plugin.TrackNames.Tests.Streams;

namespace Jellyfin.Plugin.TrackNames.Tests.Candidates;

/// <summary>
/// The local check's scoring: which tracks are candidates, their score, their kind and their reasons.
/// </summary>
public sealed class CandidateScorerTests
{
    private static readonly TrackNameWords Defaults = new(PluginConfiguration.DefaultGenericNameWords);

    /// <summary>
    /// The real-world names as the second track of a 7.1 TrueHD English movie, each a stereo English AC3 track at
    /// 192 kb/s: fewer channels, a much lower bit rate and the same language (3), plus 2 for a name that says the kind.
    /// </summary>
    [Theory]
    [InlineData("ENG - DOLBY", true, 3, null, "GenericName")]
    [InlineData("English", true, 3, null, "GenericName")]
    [InlineData("AC3 2.0", true, 3, null, "GenericName")]
    [InlineData("Stereo", true, 3, null, "GenericName")]
    [InlineData("DD 5.1", true, 3, null, "GenericName")]
    [InlineData("Commentary", true, 5, TrackKinds.Commentary, "KindOnlyName")]
    [InlineData("Commentary with Ridley Scott", false, 0, null, null)]
    [InlineData("Director's Commentary", false, 0, null, null)]
    [InlineData("Descriptive Audio", true, 5, TrackKinds.AudioDescription, "KindOnlyName")]
    [InlineData("Isolated Score", true, 5, TrackKinds.IsolatedScore, "KindOnlyName")]
    [InlineData("Original Mono", false, 0, null, null)]
    [InlineData("French", false, 0, null, null)]
    [InlineData(null, true, 3, null, "EmptyName")]
    [InlineData("Dolby Digital Plus 5.1", true, 3, null, "GenericName")]
    [InlineData("DTS-HD Master Audio 5.1", true, 3, null, "GenericName")]
    [InlineData("English AC3 2.0 192kbps", true, 3, null, "GenericName")]
    [InlineData("DD 2.0 @ 192 kbps", true, 3, null, "GenericName")]
    [InlineData("English 2.0ch", true, 3, null, "GenericName")]
    [InlineData("HE-AAC 2.0", true, 3, null, "GenericName")]
    [InlineData("Opus 2.0", true, 3, null, "GenericName")]
    [InlineData("MP3", true, 3, null, "GenericName")]
    [InlineData("DTS:X", true, 3, null, "GenericName")]
    [InlineData("DTS-ES 6.1", true, 3, null, "GenericName")]
    [InlineData("en", true, 3, null, "GenericName")]
    [InlineData("AAC 2.0 48kHz 128 kb/s", true, 3, null, "GenericName")]
    [InlineData("English AD", true, 5, TrackKinds.AudioDescription, "KindOnlyName")]
    [InlineData("Kommentar", true, 5, TrackKinds.Commentary, "KindOnlyName")]
    [InlineData("Commentaire", true, 5, TrackKinds.Commentary, "KindOnlyName")]
    [InlineData("Comentario", true, 5, TrackKinds.Commentary, "KindOnlyName")]
    [InlineData("Commento", true, 5, TrackKinds.Commentary, "KindOnlyName")]
    [InlineData("Commentaar", true, 5, TrackKinds.Commentary, "KindOnlyName")]
    [InlineData("Commentary #1", true, 5, TrackKinds.Commentary, "KindOnlyName")]
    [InlineData("Commentary 2", true, 5, TrackKinds.Commentary, "KindOnlyName")]
    [InlineData("Director Commentary", false, 0, null, null)]
    [InlineData("Cast Commentary", false, 0, null, null)]
    public void Score_TheRealWorldNames(string? name, bool candidate, int score, string? kind, string? firstReason)
    {
        var item = Read(Movie("Gladiator"), Video(0), Audio(1, null, "truehd", 8, "eng", 4_000_000, isDefault: true), Audio(2, name));

        var scored = CandidateScorer.Score(item, Defaults);

        if (!candidate)
        {
            Assert.Empty(scored);
            return;
        }

        var track = Assert.Single(scored);
        Assert.Equal(2, track.Track.AudioPosition);
        Assert.Equal(score, track.Score);
        Assert.Equal(kind, track.Kind);
        Assert.Equal([firstReason!, CandidateReasons.FewerChannels, CandidateReasons.LowerBitRate, CandidateReasons.SameLanguage], track.Reasons.Select(r => r.Code));
        Assert.All(track.Reasons, r => Assert.False(string.IsNullOrWhiteSpace(r.Text)));
    }

    [Fact]
    public void Score_TheClassicCase_BothCommentariesNamedEngDolby()
    {
        var scored = CandidateScorer.Score(Read(Movie("Gladiator"), Gladiator()), Defaults);

        Assert.Equal([2, 3], scored.Select(s => s.Track.AudioPosition));
        Assert.All(scored, s => Assert.Equal(3, s.Score));
        Assert.Equal("Its name \"ENG - DOLBY\" has only language, codec or channel words.", scored[0].Reasons[0].Text);
        Assert.Equal("Stereo while the first track has 8 channels.", scored[0].Reasons[1].Text);
        Assert.Equal("192 kb/s, at most half the first track's 4000 kb/s.", scored[0].Reasons[2].Text);
        Assert.Equal("The same language as the first track (eng).", scored[0].Reasons[3].Text);
    }

    [Fact]
    public void Score_NeverTheFirstTrack_EvenUnnamed()
    {
        var item = Read(Movie("Plain"), Video(0), Audio(1, "ENG - DOLBY", "ac3", 6, "eng", 640_000), Audio(2, "French", "ac3", 6, "fre", 640_000));

        Assert.Empty(CandidateScorer.Score(item, Defaults));
    }

    [Fact]
    public void Score_AFileWithOneAudioTrackOrNone_HasNoCandidates()
    {
        Assert.Empty(CandidateScorer.Score(Read(Movie("One"), Video(0), Audio(1, null)), Defaults));
        Assert.Empty(CandidateScorer.Score(Read(Movie("None"), Video(0)), Defaults));
    }

    [Fact]
    public void Score_ATrackWithNothingPointingAtACommentary_IsNotListed()
    {
        // A generic name and nothing else: a stereo track as loud as the stereo first, of no known language. Score 0.
        var item = Read(Movie("Bare"), Video(0), Audio(1, null, "aac", 2, null, 256_000), Audio(2, "Stereo", "aac", 2, null, 256_000));

        Assert.Empty(CandidateScorer.Score(item, Defaults));
        Assert.True(CandidateScorer.MayHaveCandidates(item, Defaults));
    }

    [Fact]
    public void Score_ACompatibilityCoreBehindTrueHd_IsNotListed()
    {
        // TrueHD 7.1 with its AC3 5.1 core as the second track: more than stereo, generic name, no flag.
        var item = Read(Movie("Core"), Video(0), Audio(1, null, "truehd", 8, "eng", 4_000_000, isDefault: true), Audio(2, "AC3 5.1", "ac3", 6, "eng", 640_000));

        Assert.Empty(CandidateScorer.Score(item, Defaults));
        Assert.Empty(CandidateScorer.Score(item with { Tracks = [item.Tracks[0], item.Tracks[1] with { StoredTitle = null }] }, Defaults));
    }

    [Fact]
    public void Score_MoreThanStereo_IsListedWhenTheNameOrAFlagSaysTheKind()
    {
        var score = Read(Movie("Score"), Video(0), Audio(1, null, "truehd", 8, "eng", 4_000_000), Audio(2, "Isolated Score", "ac3", 6, "eng", 640_000));
        var flagged = Read(Movie("Flagged"), Video(0), Audio(1, null, "truehd", 8, "eng", 4_000_000), Audio(2, "AC3 5.1", "ac3", 6, "eng", 640_000));

        Assert.Equal(TrackKinds.IsolatedScore, Assert.Single(CandidateScorer.Score(score, Defaults)).Kind);
        Assert.Empty(CandidateScorer.Score(flagged, Defaults));
        Assert.Equal(TrackKinds.Commentary, Assert.Single(CandidateScorer.Score(flagged, Defaults, new FileFlags([2], []))).Kind);
    }

    [Fact]
    public void Score_ADubInAnotherLanguage_IsNotListed_UnlessTheNameOrAFlagSaysTheKind()
    {
        // A Japanese film with an English dub called "English": fewer channels and a lower bit rate, but another language.
        var dub = Read(Movie("Dub"), Video(0), Audio(1, null, "truehd", 6, "jpn", 3_000_000, isDefault: true), Audio(2, "English", "ac3", 2, "eng", 192_000));
        var commentary = dub with { Tracks = [dub.Tracks[0], dub.Tracks[1] with { StoredTitle = "Commentary" }] };

        Assert.Empty(CandidateScorer.Score(dub, Defaults));
        Assert.True(CandidateScorer.MayHaveCandidates(dub, Defaults));
        Assert.Equal(TrackKinds.Commentary, Assert.Single(CandidateScorer.Score(commentary, Defaults)).Kind);
        Assert.Equal(TrackKinds.Commentary, Assert.Single(CandidateScorer.Score(dub, Defaults, new FileFlags([2], []))).Kind);
        Assert.DoesNotContain(Assert.Single(CandidateScorer.Score(commentary, Defaults)).Reasons, r => r.Code == CandidateReasons.SameLanguage);
    }

    [Fact]
    public void MayHaveCandidates_OnlyWithAnUnnamedTrackAfterTheFirst()
    {
        Assert.False(CandidateScorer.MayHaveCandidates(Read(Movie("One"), Video(0), Audio(1, null)), Defaults));
        Assert.False(CandidateScorer.MayHaveCandidates(Read(Movie("Named"), Audio(0, null), Audio(1, "Commentary with Ridley Scott"), Audio(2, "French")), Defaults));
        Assert.True(CandidateScorer.MayHaveCandidates(Read(Movie("Gladiator"), Gladiator()), Defaults));
    }

    [Fact]
    public void Score_UsesTheCurrentName_SoATrackNamedInJellyfinIsNoCandidate()
    {
        var item = Read(Movie("Gladiator"), Gladiator()) is var tracks
            ? tracks with { Tracks = [tracks.Tracks[0], tracks.Tracks[1] with { StoredTitle = "Commentary with Ridley Scott", HasStoredName = true }, tracks.Tracks[2]] }
            : null!;

        Assert.Equal([3], CandidateScorer.Score(item, Defaults).Select(s => s.Track.AudioPosition));
    }

    [Theory]
    [InlineData(2, 8, true)]
    [InlineData(1, 2, true)]
    [InlineData(2, 2, false)]
    [InlineData(6, 8, false)]
    [InlineData(6, 6, false)]
    [InlineData(8, 6, false)]
    public void FewerChannels_OnlyStereoOrMono_BelowTheFirstTrack(int channels, int first, bool raised)
    {
        var item = Read(Movie("Channels"), Audio(0, null, "ac3", first, null, null), Audio(1, "Commentary", "ac3", channels, null, null));

        Assert.Equal(raised, Assert.Single(CandidateScorer.Score(item, Defaults)).Reasons.Any(r => r.Code == CandidateReasons.FewerChannels));
    }

    [Fact]
    public void FewerChannels_UnknownChannels_RaiseNothing()
    {
        var first = Audio(0, null, "ac3", 6, null, null);
        var unknown = Audio(1, "Commentary", "ac3", 2, null, null);
        unknown.Channels = null;
        var firstUnknown = Audio(0, null, "ac3", 6, null, null);
        firstUnknown.Channels = null;

        Assert.Equal(2, Assert.Single(CandidateScorer.Score(Read(Movie("A"), first, unknown), Defaults)).Score);
        Assert.Equal(2, Assert.Single(CandidateScorer.Score(Read(Movie("B"), firstUnknown, Audio(1, "Commentary", "ac3", 2, null, null)), Defaults)).Score);
    }

    [Theory]
    [InlineData(320_000, 640_000, true)]
    [InlineData(192_000, 640_000, true)]
    [InlineData(321_000, 640_000, false)]
    [InlineData(640_000, 640_000, false)]
    [InlineData(192_000, null, false)]
    [InlineData(null, 640_000, false)]
    [InlineData(0, 640_000, false)]
    public void LowerBitRate_AtMostHalfTheFirstTracks(int? bitRate, int? first, bool raised)
    {
        var item = Read(Movie("BitRate"), Audio(0, null, "ac3", 2, null, first), Audio(1, "Commentary", "ac3", 2, null, bitRate));

        Assert.Equal(raised, Assert.Single(CandidateScorer.Score(item, Defaults)).Reasons.Any(r => r.Code == CandidateReasons.LowerBitRate));
    }

    [Theory]
    [InlineData("eng", "eng", true)]
    [InlineData("ENG", "eng", true)]
    [InlineData("fre", "eng", false)]
    [InlineData("und", "und", false)]
    [InlineData(null, null, false)]
    [InlineData("eng", null, false)]
    public void SameLanguage_OnlyAKnownLanguage(string? language, string? first, bool raised)
    {
        var item = Read(Movie("Language"), Audio(0, null, "ac3", 2, first, null), Audio(1, "Commentary", "ac3", 2, language, null));

        Assert.Equal(raised, Assert.Single(CandidateScorer.Score(item, Defaults)).Reasons.Any(r => r.Code == CandidateReasons.SameLanguage));
    }

    [Fact]
    public void TheFilesCommentFlag_AddsTwo_AndSaysCommentary()
    {
        var item = Read(Movie("Gladiator"), Gladiator());

        var scored = CandidateScorer.Score(item, Defaults, new FileFlags([3], []));

        Assert.Equal([3, 5], scored.Select(s => s.Score));
        Assert.Equal([null, TrackKinds.Commentary], scored.Select(s => s.Kind));
        Assert.Equal(CandidateReasons.CommentFlag, scored[1].Reasons[^1].Code);
    }

    [Fact]
    public void TheFilesVisuallyImpairedFlag_AddsTwo_AndSaysAudioDescription()
    {
        var scored = CandidateScorer.Score(Read(Movie("Gladiator"), Gladiator()), Defaults, new FileFlags([], [2]));

        Assert.Equal([5, 3], scored.Select(s => s.Score));
        Assert.Equal([TrackKinds.AudioDescription, null], scored.Select(s => s.Kind));
    }

    [Fact]
    public void TheKind_IsRecordedOnlyWhenTheEvidenceAgrees()
    {
        var item = Read(Movie("Mixed"), Audio(0, null, "truehd", 8), Audio(1, "Commentary"), Audio(2, "Commentary"), Audio(3, "Descriptive Audio"));

        var scored = CandidateScorer.Score(item, Defaults, new FileFlags([2, 4], [3]));

        // Commentary + comment flag: commentary. Commentary + visually impaired: two kinds, none recorded. Description + comment: none.
        Assert.Equal([TrackKinds.Commentary, null, null], scored.Select(s => s.Kind));
        Assert.Equal([6, 6, 6], scored.Select(s => s.Score));
    }

    [Fact]
    public void Flags_OnTheFirstTrackOrANamedTrack_ChangeNothing()
    {
        var item = Read(Movie("Gladiator"), Video(0), Audio(1, null, "truehd", 8), Audio(2, "Commentary with Ridley Scott"), Audio(3, "ENG - DOLBY"));

        var scored = CandidateScorer.Score(item, Defaults, new FileFlags([1, 2], [1, 2]));

        Assert.Equal([3], scored.Select(s => s.Track.AudioPosition));
        Assert.Equal(2, scored[0].Score);
    }

    [Fact]
    public void Score_IgnoresExternalAudio_AsTheReaderDoes()
    {
        var item = Read(Movie("External"), ExternalAudio(0, "Commentary"), Video(1), Audio(2, null, "truehd", 8), Audio(3, "Stereo"));

        var track = Assert.Single(CandidateScorer.Score(item, Defaults));

        Assert.Equal(2, track.Track.AudioPosition);
        Assert.Equal(3, track.Track.StreamIndex);
    }
}
