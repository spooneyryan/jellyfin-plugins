using System;
using System.Text.Json;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Model.Entities;
using Xunit;
using static Jellyfin.Plugin.TrackNames.Tests.Streams;

namespace Jellyfin.Plugin.TrackNames.Tests.Tracks;

/// <summary>
/// Fingerprints: "still the same track" and "the file was replaced", the two questions a kept name asks before it is put
/// back.
/// </summary>
public sealed class TrackFingerprintTests
{
    private static readonly TrackFingerprint Recorded = new(2, 3, "ac3", 2, "eng", 9_300_000, "ENG - DOLBY", 192_000, 48_000);

    [Fact]
    public void Of_TakesTheTrackAndTheFilesFacts()
    {
        var movie = Movie("Gladiator");

        var fingerprint = Read(movie, Gladiator()).Fingerprint(2);

        Assert.Equal(Recorded, fingerprint);
    }

    [Fact]
    public void Match_TheSameTrack_IsSame()
    {
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded, Recorded with { }));
        Assert.Empty(TrackFingerprint.Differences(Recorded, Recorded));
    }

    [Fact]
    public void Match_OnlyTheFilesTitleChanged_IsTheSameTrackWithANewTitle()
    {
        Assert.Equal(TrackMatch.SameTrackNewTitle, TrackFingerprint.Match(Recorded, Recorded with { FileTitle = "Commentary with Ridley Scott" }));
        Assert.Equal(TrackMatch.SameTrackNewTitle, TrackFingerprint.Match(Recorded, Recorded with { FileTitle = null }));
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded with { FileTitle = null }, Recorded with { FileTitle = string.Empty }));
        Assert.Equal(TrackMatch.SameTrackNewTitle, TrackFingerprint.Match(Recorded, Recorded with { FileTitle = "eng - dolby" }));
    }

    public static TheoryData<int> Differents => new(System.Linq.Enumerable.Range(0, DifferentCases.Length));

    private static (string Field, TrackFingerprint Current)[] DifferentCases =>
    [
        ("AudioPosition", Recorded with { AudioPosition = 3 }),
        ("AudioTracks", Recorded with { AudioTracks = 4 }),
        ("Codec", Recorded with { Codec = "eac3" }),
        ("Channels", Recorded with { Channels = 6 }),
        ("Channels", Recorded with { Channels = null }),
        ("Language", Recorded with { Language = "fre" }),
        ("Language", Recorded with { Language = "und" }),
        ("DurationMs", Recorded with { DurationMs = 9_300_000 + TrackFingerprint.DurationToleranceMs + 1 }),
        ("DurationMs", Recorded with { DurationMs = 9_300_000 - TrackFingerprint.DurationToleranceMs - 1 }),
        ("BitRate", Recorded with { BitRate = 224_000 }),
        ("BitRate", Recorded with { BitRate = 160_000 }),
        ("SampleRate", Recorded with { SampleRate = 44_100 }),
    ];

    [Theory]
    [MemberData(nameof(Differents))]
    public void Match_AnotherTrack_IsDifferent_NamingTheField(int number)
    {
        var (field, current) = DifferentCases[number];

        Assert.Equal(TrackMatch.Different, TrackFingerprint.Match(Recorded, current));
        Assert.Equal([field], TrackFingerprint.Differences(Recorded, current));
    }

    [Fact]
    public void Match_BitRateWithinTenPercent_IsTheSame_AndProfileLayoutAndRates_CountOnlyWhenBothSidesKnowThem()
    {
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded, Recorded with { BitRate = 210_000 }));
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded, Recorded with { BitRate = 175_000 }));
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded, Recorded with { BitRate = null, SampleRate = null, Profile = "LC", ChannelLayout = "stereo" }));
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded with { BitRate = null, SampleRate = 0 }, Recorded));

        var dts = Recorded with { Codec = "dts", Channels = 6, Profile = "DTS-HD MA", ChannelLayout = "5.1(side)" };
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(dts, dts with { Profile = " dts-hd ma ", ChannelLayout = "5.1(SIDE)" }));
        Assert.Equal(["Profile"], TrackFingerprint.Differences(dts, dts with { Profile = "DTS" }));
        Assert.Equal(["ChannelLayout"], TrackFingerprint.Differences(dts, dts with { ChannelLayout = "5.1" }));
    }

    [Fact]
    public void Check_SiblingTracks_InTheSameFile_KeepTheirPositions()
    {
        // Gladiator's two "ENG - DOLBY" tracks are alike in everything but their position; the file is the one recorded.
        var movie = Movie("Gladiator");
        var tracks = Read(movie, Gladiator());

        Assert.Equal(TrackMatch.Same, TrackFingerprint.Check(tracks.File, Recorded, tracks));
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Check(tracks.File, Recorded with { AudioPosition = 3 }, tracks));
    }

    [Fact]
    public void Check_SiblingTracks_InAChangedFile_AreAmbiguous()
    {
        // The file was replaced (another size), and its two stereo tracks still look alike: position 2 can't be trusted.
        var before = Read(Movie("Gladiator"), Gladiator());
        var replaced = Movie("Gladiator", before.ItemId, size: 31_457_280_123, written: Written.AddDays(3));
        var after = Read(replaced, Gladiator());

        Assert.Equal(TrackMatch.Ambiguous, TrackFingerprint.Check(before.File, Recorded, after));
        Assert.Equal(TrackMatch.Ambiguous, TrackFingerprint.Check(before.File, Recorded with { AudioPosition = 3 }, after));
        Assert.Equal(TrackMatch.Ambiguous, TrackFingerprint.Check(before.File with { Size = null }, Recorded, after));
    }

    [Fact]
    public void Check_SiblingTracks_Swapped_InAChangedFile_IsDifferent()
    {
        // Recorded: position 2 was the 192 kb/s commentary, position 3 a 96 kb/s one. The new file has them the other way
        // round; the bit rate tells, so the name at position 2 must not be put back.
        MediaStream[] Rows(int second, int third) =>
        [
            Video(0),
            Audio(1, null, "truehd", 8, "eng", 4_000_000, isDefault: true),
            Audio(2, "ENG - DOLBY", "ac3", 2, "eng", second),
            Audio(3, "ENG - DOLBY", "ac3", 2, "eng", third),
        ];
        var before = Read(Movie("Gladiator"), Rows(192_000, 96_000));
        var recorded = before.Fingerprint(2)!;
        var after = Read(Movie("Gladiator", before.ItemId, size: 31_457_280_123, written: Written.AddDays(3)), Rows(96_000, 192_000));

        Assert.Equal(TrackMatch.Different, TrackFingerprint.Check(before.File, recorded, after));
        Assert.Equal(["BitRate"], TrackFingerprint.Differences(recorded, after.Fingerprint(2)!));

        // Not swapped: the bit rate tells them apart, so the changed file's position 2 is still the same track.
        var kept = Read(Movie("Gladiator", before.ItemId, size: 31_457_280_123, written: Written.AddDays(3)), Rows(192_000, 96_000));
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Check(before.File, recorded, kept));
    }

    [Fact]
    public void Check_AMovedFile_IsTheSameFile_SoSiblingsDontMatter()
    {
        var before = Read(Movie("Gladiator"), Gladiator());
        var moved = Movie("Gladiator", before.ItemId);
        moved.Path = @"C:\media\Moved\Gladiator.mkv";

        Assert.Equal(TrackMatch.Same, TrackFingerprint.Check(before.File, Recorded, Read(moved, Gladiator())));
    }

    [Fact]
    public void Check_TheTrackAtThePositionDiffers_IsDifferent_EvenIfASiblingMatches()
    {
        var before = Read(Movie("Gladiator"), Gladiator());
        var after = Read(
            Movie("Gladiator", before.ItemId, size: 1, written: Written.AddDays(3)),
            Video(0),
            Audio(1, null, "truehd", 8, "eng", 4_000_000, isDefault: true),
            Audio(2, "Commentary", "aac", 2, "eng", 128_000),
            Audio(3, "ENG - DOLBY", "ac3", 2, "eng", 192_000));

        Assert.Equal(TrackMatch.Different, TrackFingerprint.Check(before.File, Recorded, after));
    }

    [Fact]
    public void Match_NoTrackAtThePosition_IsDifferent()
    {
        Assert.Equal(TrackMatch.Different, TrackFingerprint.Match(Recorded, null));
    }

    [Fact]
    public void Match_ComparesCodecAndLanguageWithoutCase_AndUnknownLanguagesAlike()
    {
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded, Recorded with { Codec = " AC3 ", Language = "ENG" }));
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded with { Language = "und" }, Recorded with { Language = null }));
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded with { Language = string.Empty }, Recorded with { Language = "zxx" }));
    }

    [Fact]
    public void Match_DurationWithinTheTolerance_OrUnknown_IsTheSame()
    {
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded, Recorded with { DurationMs = 9_300_000 + TrackFingerprint.DurationToleranceMs }));
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded, Recorded with { DurationMs = null }));
        Assert.Equal(TrackMatch.Same, TrackFingerprint.Match(Recorded with { DurationMs = null }, Recorded));
    }

    [Fact]
    public void Match_ARemuxWithAnotherTrackOrder_IsDifferent()
    {
        // The same file remuxed with the commentaries swapped to the front: the track at position 2 is now the 7.1 one.
        var movie = Movie("Gladiator");
        var remuxed = Read(movie, Video(0), Audio(1, "ENG - DOLBY"), Audio(2, null, "truehd", 8, "eng", 4_000_000), Audio(3, "ENG - DOLBY"));

        Assert.Equal(TrackMatch.Different, TrackFingerprint.Match(Recorded, remuxed.Fingerprint(2)));
        Assert.Equal(["Codec", "Channels", "BitRate"], TrackFingerprint.Differences(Recorded, remuxed.Fingerprint(2)!));
    }

    [Fact]
    public void Fingerprint_RoundTripsThroughTheStoresJson()
    {
        var json = JsonSerializer.Serialize(Recorded, JsonStoreFormat.Options);

        Assert.Equal(Recorded, JsonSerializer.Deserialize<TrackFingerprint>(json, JsonStoreFormat.Options));
        Assert.Contains("\"FileTitle\": \"ENG - DOLBY\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void FileIdentity_SameMovedChangedUnknown()
    {
        var path = OperatingSystem.IsWindows() ? @"C:\media\Gladiator\Gladiator.mkv" : "/media/Gladiator/Gladiator.mkv";
        var file = new FileIdentity(path, 31_457_280_000, Written);

        Assert.Equal(FileIdentityMatch.Same, FileIdentity.Compare(file, file with { }));
        Assert.Equal(FileIdentityMatch.Moved, FileIdentity.Compare(file, file with { Path = path.Replace("Gladiator", "Moved", StringComparison.Ordinal) }));
        Assert.Equal(FileIdentityMatch.Changed, FileIdentity.Compare(file, file with { Size = 31_457_280_001 }));
        Assert.Equal(FileIdentityMatch.Changed, FileIdentity.Compare(file, file with { LastWriteUtc = Written.AddSeconds(1) }));
        Assert.Equal(FileIdentityMatch.Changed, FileIdentity.Compare(file, file with { Path = OperatingSystem.IsWindows() ? @"C:\other.mkv" : "/other.mkv", Size = 1 }));
        Assert.Equal(FileIdentityMatch.Unknown, FileIdentity.Compare(file, file with { Size = null }));
        Assert.Equal(FileIdentityMatch.Unknown, FileIdentity.Compare(file with { LastWriteUtc = null }, file));
    }

    // Windows' paths ignore case and take either slash; Linux's are compared as written: another case, or a backslash
    // (a character of a name there), is another file.
    [Theory]
    [InlineData(@"C:\media\Gladiator\Gladiator.mkv", "c:/MEDIA/Gladiator/Gladiator.mkv", true, false)]
    [InlineData(@"C:\media\Gladiator\Gladiator.mkv", @"C:\media\Gladiator\Gladiator.mkv", true, true)]
    [InlineData("/media/Gladiator/Gladiator.mkv", "/media/Gladiator/Gladiator.mkv", true, true)]
    [InlineData("/media/Gladiator/Gladiator.mkv", "/media/gladiator/Gladiator.mkv", true, false)]
    [InlineData("/media/Gladiator/Gladiator.mkv", @"/media\Gladiator/Gladiator.mkv", true, false)]
    [InlineData("/media/Gladiator/Gladiator.mkv", "/media/Gladiator/Gladiator.mkv ", false, false)]
    public void FileIdentity_APathsCaseAndSlashes_CountOnWindowsOnly(string recorded, string current, bool sameOnWindows, bool sameElsewhere)
    {
        var file = new FileIdentity(recorded, 31_457_280_000, Written);
        var expected = (OperatingSystem.IsWindows() ? sameOnWindows : sameElsewhere) ? FileIdentityMatch.Same : FileIdentityMatch.Moved;

        Assert.Equal(expected, FileIdentity.Compare(file, file with { Path = current }));
    }

    [Fact]
    public void FileIdentity_ComparesTimesToTheSecond_InUtc()
    {
        var file = new FileIdentity(@"C:\media\Gladiator\Gladiator.mkv", 31_457_280_000, Written.AddMilliseconds(250));

        Assert.Equal(FileIdentityMatch.Same, FileIdentity.Compare(file, file with { LastWriteUtc = Written }));
        Assert.Equal(FileIdentityMatch.Same, FileIdentity.Compare(file, file with { LastWriteUtc = Written.AddMilliseconds(999) }));
        Assert.Equal(FileIdentityMatch.Changed, FileIdentity.Compare(file, file with { LastWriteUtc = Written.AddSeconds(1) }));
        Assert.Equal(FileIdentityMatch.Changed, FileIdentity.Compare(file, file with { LastWriteUtc = Written.AddTicks(-1) }));
        Assert.Equal(FileIdentityMatch.Same, FileIdentity.Compare(file, file with { LastWriteUtc = Written.ToLocalTime() }));
        Assert.Equal(FileIdentityMatch.Same, FileIdentity.Compare(file, file with { LastWriteUtc = DateTime.SpecifyKind(Written, DateTimeKind.Unspecified) }));
    }

    [Fact]
    public void FileIdentity_FromFileSystem_ReadsTheEntry_OrGivesNull()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tracknames-identity-" + Guid.NewGuid().ToString("N") + ".mkv");
        System.IO.File.WriteAllBytes(path, new byte[1234]);
        try
        {
            System.IO.File.SetLastWriteTimeUtc(path, Written);

            var file = FileIdentity.FromFileSystem(path);

            Assert.NotNull(file);
            Assert.Equal(path, file.Path);
            Assert.Equal(1234, file.Size);
            Assert.Equal(Written, file.LastWriteUtc);
            Assert.Equal(DateTimeKind.Utc, file.LastWriteUtc!.Value.Kind);
            Assert.Equal(FileIdentityMatch.Same, FileIdentity.Compare(new FileIdentity(path, 1234, Written), file));
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        Assert.Null(FileIdentity.FromFileSystem(path));
        Assert.Null(FileIdentity.FromFileSystem(null));
        Assert.Null(FileIdentity.FromFileSystem("  "));
    }

    [Fact]
    public void FileIdentity_RoundTripsThroughTheStoresJson()
    {
        var file = new FileIdentity(@"C:\media\Gladiator\Gladiator.mkv", 31_457_280_000, Written);

        var back = JsonSerializer.Deserialize<FileIdentity>(JsonSerializer.Serialize(file, JsonStoreFormat.Options), JsonStoreFormat.Options);

        Assert.Equal(file, back);
        Assert.Equal(FileIdentityMatch.Same, FileIdentity.Compare(file, back!));
    }
}
