using System.Linq;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files.Mkv;

/// <summary>
/// <c>mkvmerge -J</c>'s answer and ffprobe's, read.
/// </summary>
public sealed class MkvTrackListTests
{
    // Trimmed from mkvmerge v96.0's answer for a file made by mkvmerge, with a track tag added.
    private const string Identify = """
        {
          "attachments": [{ "content_type": "image/jpeg", "file_name": "cover.jpg", "id": 0 }],
          "container": { "properties": { "title": "Gladiator" }, "recognized": true, "supported": true, "type": "Matroska" },
          "errors": [],
          "tracks": [
            { "codec": "AVC/H.264/MPEG-4p10", "id": 0, "properties": { "codec_id": "V_MPEG4/ISO/AVC", "language": "und", "uid": 1 }, "type": "video" },
            { "codec": "AC-3", "id": 1, "properties": { "audio_channels": 6, "codec_id": "A_AC3", "language": "ger", "language_ietf": "de", "track_name": "Deutsch", "uid": 18446744073709551615, "flag_commentary": false }, "type": "audio" },
            { "codec": "AAC", "id": 2, "properties": { "audio_channels": 2, "codec_id": "A_AAC", "language": "eng", "track_name": "Stereo", "tag_title": "Director's commentary", "uid": 12345 }, "type": "audio" },
            { "codec": "SubRip/SRT", "id": 3, "properties": { "codec_id": "S_TEXT/UTF8", "uid": 99 }, "type": "subtitles" }
          ],
          "warnings": []
        }
        """;

    [Fact]
    public void Identify_IsRead_WithUidsAsTheirDecimalText_AndATrackTagsTitle()
    {
        var list = MkvTrackList.Parse(Identify)!;

        Assert.True(list.ReadsCleanly);
        Assert.Equal(4, list.Tracks.Count);
        var audio = list.AudioTracks;
        Assert.Equal(2, audio.Count);
        Assert.Equal(("18446744073709551615", "Deutsch", 6, "ger", "de", (bool?)false, (string?)null), (audio[0].Uid, audio[0].Name, audio[0].Channels, audio[0].Language, audio[0].LanguageIetf, audio[0].FlagCommentary, audio[0].TagTitle));
        Assert.Equal(("12345", (bool?)null, "Director's commentary"), (audio[1].Uid, audio[1].FlagCommentary, audio[1].TagTitle));
        Assert.Equal("Director's commentary", MkvTrackMatch.ShownName(audio[1]));
    }

    [Theory]
    [InlineData("""{ "container": { "recognized": false, "supported": false }, "errors": ["The type of file 'a.mkv' could not be recognized."], "tracks": [] }""")]
    [InlineData("""{ "container": { "recognized": true, "supported": true, "type": "QuickTime/MP4" }, "errors": [], "tracks": [] }""")]
    [InlineData("""{ "container": { "recognized": true, "supported": true, "type": "Matroska" }, "errors": ["Error: The file is damaged."], "tracks": [] }""")]
    public void AFileThatIsntWholeMatroska_DoesntReadCleanly(string json)
    {
        Assert.False(MkvTrackList.Parse(json)!.ReadsCleanly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mkvmerge v96.0")]
    [InlineData("[1, 2]")]
    public void NotMkvmergesJson_IsNull(string? json)
    {
        Assert.Null(MkvTrackList.Parse(json));
    }

    [Fact]
    public void FfprobesAnswer_IsRead_TitlesCaseInsensitively_WithTheCommentaryDisposition()
    {
        var streams = ProbedStreams.Parse("""
            { "streams": [
              { "index": 0, "codec_name": "h264", "codec_type": "video", "disposition": { "comment": 0, "attached_pic": 0 } },
              { "index": 1, "codec_name": "ac3", "codec_type": "audio", "channels": 2, "tags": { "TITLE": "Tagged" }, "disposition": { "comment": 1 } },
              { "index": 2, "codec_name": "mjpeg", "codec_type": "video", "disposition": { "attached_pic": 1 } }
            ] }
            """)!;

        Assert.Equal(3, streams.Streams.Count);
        var audio = Assert.Single(streams.Audio);
        Assert.Equal(("Tagged", true, 2), (audio.Title, audio.Comment, audio.Channels));
        Assert.True(streams.Streams[2].AttachedPicture);
        Assert.Equal(["-v", "error"], ProbedStreams.Arguments("a.mkv").Take(2));
        Assert.Equal("a.mkv", ProbedStreams.Arguments("a.mkv")[^1]);
    }
}
