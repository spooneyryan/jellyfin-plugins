using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files.Mkv;

/// <summary>
/// The file's tracks against the streams Jellyfin stored, and the title-tag refusal.
/// </summary>
public sealed class MkvTrackMatchTests
{
    private static readonly MediaStream[] Stored =
    [
        Streams.Video(0),
        Streams.Audio(1, null, "truehd", 8, "eng"),
        Streams.Audio(2, "ENG - DOLBY", "ac3", 2, "ger"),
        Streams.Subtitle(3),
        Streams.ExternalSubtitle(4),
        Streams.ExternalAudio(5, "External"),
    ];

    [Fact]
    public void TheSameTracks_Match_ExternalStreamsLeftOut_AndAB_LanguageMatchesItsT_Twin()
    {
        Assert.Null(MkvTrackMatch.Compare(File(), Stored, new Dictionary<int, string?>()));
        Assert.Null(MkvTrackMatch.Compare(File(language: "deu"), Stored, new Dictionary<int, string?>()));
    }

    [Fact]
    public void ANameKeptInJellyfin_IsComparedAsTheFilesOwnTitle()
    {
        var kept = Stored.Select(Copy).ToArray();
        kept[2].Title = "Kept in Jellyfin";

        Assert.Null(MkvTrackMatch.Compare(File(), kept, new Dictionary<int, string?> { [2] = "ENG - DOLBY" }));
        Assert.Equal(MkvTrackMatch.TracksDiffer, MkvTrackMatch.Compare(File(), kept, new Dictionary<int, string?>())!.Code);
    }

    [Theory]
    [InlineData("count", "3 audio")]
    [InlineData("codec", "is A_DTS in the file")]
    [InlineData("channels", "6 channels")]
    [InlineData("language", "language is fre")]
    [InlineData("name", "names audio track 2")]
    public void AnyDifference_IsRefused_SayingWhich(string what, string says)
    {
        var file = what switch
        {
            "count" => File(extraAudio: true),
            "codec" => File(codec: "A_DTS"),
            "channels" => File(channels: 6),
            "language" => File(language: "fre"),
            _ => File(name: "Other")
        };

        var refusal = MkvTrackMatch.Compare(file, Stored, new Dictionary<int, string?>())!;

        Assert.Equal(MkvTrackMatch.TracksDiffer, refusal.Code);
        Assert.Contains(says, refusal.Text, System.StringComparison.Ordinal);
        Assert.Contains("Nothing was changed", refusal.Text, System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("A_AC3", "ac3")]
    [InlineData("A_EAC3", "eac3")]
    [InlineData("A_DTS", "dts")]
    [InlineData("A_TRUEHD", "truehd")]
    [InlineData("A_AAC/MPEG4/LC", "aac")]
    [InlineData("A_PCM/INT/LIT", "pcm_s16le")]
    [InlineData("A_FLAC", "flac")]
    [InlineData("A_OPUS", "opus")]
    [InlineData("A_MPEG/L3", "mp3")]
    public void CodecIds_MatchFfprobesNames(string codecId, string stored)
    {
        Assert.True(MkvTrackMatch.SameAudioCodec(codecId, stored));
        Assert.False(MkvTrackMatch.SameAudioCodec(codecId, "vorbis"));
    }

    [Fact]
    public void ATitleTag_IsRefused_ATrackWithoutOne_IsNt()
    {
        var file = File();
        var tagged = file.AudioTracks[1] with { TagTitle = "Director's commentary" };

        Assert.Null(MkvTrackMatch.CheckTitleTag(2, file.AudioTracks[1]));
        var refusal = MkvTrackMatch.CheckTitleTag(2, tagged)!;
        Assert.Equal(MkvTrackMatch.TitleTag, refusal.Code);
        Assert.Contains("\"Director's commentary\"", refusal.Text, System.StringComparison.Ordinal);
        Assert.Contains("remove the tag with MKVToolNix", refusal.Text, System.StringComparison.Ordinal);
    }

    [Fact]
    public void AFileThatIsntWholeMatroska_IsRefused()
    {
        var file = File() with { Errors = ["The file is damaged."] };

        var refusal = MkvTrackMatch.Compare(file, Stored, new Dictionary<int, string?>())!;

        Assert.Equal(MkvTrackMatch.NotMatroska, refusal.Code);
        Assert.Contains("The file is damaged.", refusal.Text, System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MP4/QuickTime")]
    [InlineData("MPEG transport stream")]
    public void AFileMkvmergeReadsAsAnotherContainer_IsRefused_SayingWhich(string type)
    {
        var file = File() with { ContainerType = type };

        var refusal = MkvTrackMatch.Compare(file, Stored, new Dictionary<int, string?>())!;

        Assert.Equal(MkvTrackMatch.NotMatroska, refusal.Code);
        Assert.Contains("isn't a Matroska file, whatever its name says: MKVToolNix reads it as " + type + ".", refusal.Text, System.StringComparison.Ordinal);
    }

    private static MkvTrackList File(string language = "ger", string codec = "A_AC3", int channels = 2, string? name = "ENG - DOLBY", bool extraAudio = false)
    {
        var tracks = new List<MkvTrack>
        {
            new() { Id = 0, Type = MkvTrackList.Video, CodecId = "V_MPEG4/ISO/AVC", Uid = "1" },
            new() { Id = 1, Type = MkvTrackList.Audio, CodecId = "A_TRUEHD", Uid = "2", Channels = 8, Language = "eng" },
            new() { Id = 2, Type = MkvTrackList.Audio, CodecId = codec, Codec = codec, Uid = "3", Channels = channels, Language = language, Name = name },
            new() { Id = 3, Type = MkvTrackList.Subtitles, CodecId = "S_TEXT/UTF8", Uid = "4" },
        };
        if (extraAudio)
        {
            tracks.Add(new() { Id = 4, Type = MkvTrackList.Audio, CodecId = "A_AC3", Uid = "5", Channels = 2 });
        }

        return new MkvTrackList(true, "Matroska", [], tracks);
    }

    private static MediaStream Copy(MediaStream s) => Overrides.OverrideFixture.RowRepository.Copy(s);
}
