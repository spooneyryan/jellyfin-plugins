using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.Tests.Jobs;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files.Mp4;

/// <summary>
/// The MP4 writer's checks: the refusals before a copy (a timecode or other data track a copy would drop, a fragmented
/// file, an unknown or encrypted codec), the file matched with Jellyfin's rows, and the copy against the original: the
/// same streams with only the asked names and commentary disposition changed, the same starts, durations, chapters,
/// global tags and size; the original read as its index stores it, and the copy read the same as the original.
/// </summary>
public sealed class Mp4CheckTests : IDisposable
{
    private static readonly Dictionary<int, (string? Name, bool Comment)> Renamed = new() { [2] = ("Commentary", true) };
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static Mp4Probe Probe(Action<JsonObject>? change = null)
    {
        var model = SyntheticMp4.Gladiator();
        change?.Invoke(model);
        return Mp4Probe.Parse(model.ToJsonString())!;
    }

    // The copy as ffmpeg makes it: the chapters' text track made again, the second audio track renamed and a commentary.
    private static Mp4Probe Copy(Action<JsonObject>? spoil = null) => Probe(m =>
    {
        m["streams"]![2]!["tags"]!["title"] = "Commentary";
        m["streams"]![2]!["disposition"]!["comment"] = 1;
        m["format"]!["tags"]!["encoder"] = "Lavf62";
        spoil?.Invoke(m);
    });

    private Mp4Layout Layout(bool fragmented = false)
    {
        var path = _temp.Combine(Guid.NewGuid().ToString("N") + ".mp4");
        SyntheticMp4.Write(path, SyntheticMp4.Gladiator(), extraBoxes: fragmented ? ["moof"] : []);
        return Mp4Layout.Read(path)!;
    }

    [Fact]
    public void AFilmWithChapters_ACoverAndSubtitles_IsNotRefused()
    {
        var probe = Probe(m => m["streams"]!.AsArray().Add(SyntheticMp4.Stream(6, "video", "mjpeg", "jpeg", frames: 1, picture: true)));

        Assert.Empty(Mp4Check.Refusals(probe, Layout()));
        Assert.True(Mp4Check.IsChapterTrack(probe.Streams[5], probe));
    }

    [Fact]
    public void ATimecodeTrack_AnotherDataTrack_AndAChaptersTrackWithoutChapters_AreRefused()
    {
        var timecode = Probe(m => m["streams"]!.AsArray().Add(SyntheticMp4.Stream(6, "data", null, "tmcd", frames: 1)));
        var refusal = Assert.Single(Mp4Check.Refusals(timecode, Layout()));
        Assert.Equal((Mp4Check.DataTrack, true), (refusal.Code, refusal.Text.Contains("a timecode track", StringComparison.Ordinal)));

        var other = Probe(m => m["streams"]!.AsArray().Add(SyntheticMp4.Stream(6, "data", null, "gpmd", frames: 1)));
        Assert.Contains("a data track (gpmd)", Assert.Single(Mp4Check.Refusals(other, Layout())).Text, StringComparison.Ordinal);

        var noChapters = Probe(m => m["chapters"] = new JsonArray());
        Assert.Equal(Mp4Check.DataTrack, Assert.Single(Mp4Check.Refusals(noChapters, Layout())).Code);
    }

    [Fact]
    public void AFragmentedFile_AFileWithoutAnIndex_AndAnEncryptedOrUnknownCodec_AreRefused()
    {
        Assert.Equal(Mp4Check.Layout, Assert.Single(Mp4Check.Refusals(Probe(), Layout(fragmented: true))).Code);
        Assert.Equal(Mp4Check.Layout, Assert.Single(Mp4Check.Refusals(Probe(), null)).Code);
        Assert.Equal(Mp4Check.UnsupportedStream, Assert.Single(Mp4Check.Refusals(Probe(m => m["streams"]![1]!["codec_tag_string"] = "enca"), Layout())).Code);
        Assert.Equal(Mp4Check.UnsupportedStream, Assert.Single(Mp4Check.Refusals(Probe(m => m["streams"]![1]!["codec_name"] = "none"), Layout())).Code);
    }

    [Theory]
    [InlineData("mpegts", "mpegts (an MPEG transport stream)")]
    [InlineData("matroska,webm", "Matroska")]
    [InlineData("avi", "AVI")]
    [InlineData(null, "doesn't say what the file is")]
    [InlineData("", "doesn't say what the file is")]
    public void AFileFfprobeDoesntReadAsAnMp4_IsRefusedWhateverItsName_AndAloneWithItsReason(string? format, string said)
    {
        var probe = Probe(m => m["format"]!["format_name"] = format);

        // Even with an MP4's boxes in front (the layout read), the container ffprobe reports decides.
        var refusal = Assert.Single(Mp4Check.Refusals(probe, Layout()));
        Assert.Equal(Mp4Check.NotMp4, refusal.Code);
        Assert.Contains(said, refusal.Text, StringComparison.Ordinal);
        Assert.Contains("more than a rename", refusal.Text, StringComparison.Ordinal);
        Assert.Equal(Mp4Check.NotMp4, Assert.Single(Mp4Check.Refusals(probe, null)).Code);
    }

    [Theory]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", true)]
    [InlineData("mp4", true)]
    [InlineData("mov", true)]
    [InlineData("mpegts", false)]
    [InlineData("matroska,webm", false)]
    [InlineData("mp4x", false)]
    [InlineData(null, false)]
    public void IsMp4_IsFfprobesMp4Reader(string? format, bool expected)
    {
        Assert.Equal(expected, Mp4Check.IsMp4(format));
    }

    [Fact]
    public void TheFile_MatchesJellyfinsRows_ByCountsCodecsChannelsLanguagesAndNames()
    {
        var model = SyntheticMp4.Gladiator();
        var probe = Mp4Probe.Parse(model.ToJsonString())!;
        var rows = SyntheticMp4.Rows(model);
        var titles = new Dictionary<int, string?> { [1] = null, [2] = "ENG - DOLBY", [3] = "ENG - DOLBY" };
        Assert.Null(Mp4Check.Match(probe, rows, titles));

        Assert.Contains("audio track 2 is ac3 in the file and eac3", Mp4Check.Match(probe, rows.Select(r => r.Index == 2 ? Clone(r, codec: "eac3") : r).ToList(), titles)!.Text, StringComparison.Ordinal);
        Assert.Contains("has 2 channels in the file and 6", Mp4Check.Match(probe, rows.Select(r => r.Index == 2 ? Clone(r, channels: 6) : r).ToList(), titles)!.Text, StringComparison.Ordinal);
        Assert.Contains("language is eng in the file and fre", Mp4Check.Match(probe, rows.Select(r => r.Index == 3 ? Clone(r, language: "fre") : r).ToList(), titles)!.Text, StringComparison.Ordinal);
        Assert.Contains("read \"Stereo\"", Mp4Check.Match(probe, rows, new Dictionary<int, string?> { [2] = "Stereo" })!.Text, StringComparison.Ordinal);
        Assert.Contains("1 video, 3 audio and 1 subtitle", Mp4Check.Match(probe, rows.Where(r => r.Index != 4).ToList(), titles)!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ACopyWithTheAskedChange_ChecksOut()
    {
        Assert.Null(Mp4Check.CompareCopy(Probe(), Copy(), Renamed));
        Assert.Null(Mp4Check.ComparePackets(Read(Probe()), Read(Copy())));
    }

    [Theory]
    [InlineData("streams.2.tags.title", "Other", "is named \"Other\" in the copy, not \"Commentary\"")]
    [InlineData("streams.3.tags.title", "Other", "audio stream 3 is named \"Other\"")]
    [InlineData("streams.4.tags.title", "", "subtitle stream 1 is named \"\" in the copy, not \"English\"")]
    [InlineData("streams.2.disposition.comment", "0", "audio stream 2's comment disposition is not set")]
    [InlineData("streams.1.disposition.default", "0", "audio stream 1's default disposition is not set")]
    [InlineData("streams.1.disposition.forced", "1", "audio stream 1's forced disposition is set")]
    [InlineData("streams.1.codec_name", "eac3", "audio stream 1's codec is aac in the original and eac3")]
    [InlineData("streams.1.profile", "HE-AAC", "audio stream 1's profile is LC")]
    [InlineData("streams.1.channels", "2", "audio stream 1's channels is 6")]
    [InlineData("streams.1.channel_layout", "stereo", "channel layout is 5.1")]
    [InlineData("streams.1.sample_rate", "44100", "sample rate is 48000")]
    [InlineData("streams.0.width", "1280", "video stream 1's width is 1920")]
    [InlineData("streams.0.pix_fmt", "yuv420p10le", "pixel format is yuv420p")]
    [InlineData("streams.0.nb_frames", "2499", "video stream 1's frame count is 2500")]
    [InlineData("streams.3.tags.language", "fre", "audio stream 3's language is eng")]
    [InlineData("streams.3.tags.handler_name", "Stereo", "handler name is \"Stereo\"")]
    [InlineData("streams.0.duration", "99.8", "video stream 1 lasts 99.8 s in the copy and 100 s")]
    [InlineData("format.duration", "100.2", "the copy lasts 100.2 s and the original 100 s")]
    [InlineData("format.tags.title", "Gladiator 2", "the global tag title is \"Gladiator 2\"")]
    [InlineData("chapters.1.start_time", "50.5", "chapter 2 is \"Battle\" at 50.5 s in the copy")]
    [InlineData("chapters.1.tags.title", "Fight", "chapter 2 is \"Fight\"")]
    public void ACopyThatDiffers_InAnythingButTheAskedChange_DoesntCheckOut(string field, string value, string expected)
    {
        var problem = Mp4Check.CompareCopy(Probe(), Copy(m => Set(m, field, value)), Renamed);

        Assert.NotNull(problem);
        Assert.Contains(expected, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void ACopyWithAStreamMoreOrLess_ADurationWithinATenth_AndTheMuxersOwnTags()
    {
        Assert.Contains("the copy has 4 streams and the original 5", Mp4Check.CompareCopy(Probe(), Copy(m => m["streams"]!.AsArray().RemoveAt(4)), Renamed), StringComparison.Ordinal);
        Assert.Null(Mp4Check.CompareCopy(Probe(), Copy(m => m["format"]!["duration"] = "100.05"), Renamed));
        Assert.Null(Mp4Check.CompareCopy(Probe(), Copy(m => m["format"]!["tags"]!["compatible_brands"] = "isom"), Renamed));
        Assert.Contains("the copy has 1 chapters and the original 2", Mp4Check.CompareCopy(Probe(), Copy(m => m["chapters"]!.AsArray().RemoveAt(1)), Renamed), StringComparison.Ordinal);
    }

    [Fact]
    public void TheSizes_MayDifferByOnePercent()
    {
        var original = Probe() with { Size = 1_000_000 };
        Assert.Null(Mp4Check.CompareCopy(original, Copy() with { Size = 1_009_000 }, Renamed));
        Assert.Contains("the copy is 1011000 bytes and the original 1000000", Mp4Check.CompareCopy(original, Copy() with { Size = 1_011_000 }, Renamed), StringComparison.Ordinal);
    }

    [Fact]
    public void AStreamThatStartsElsewhere_DoesntCheckOut_ButAMillisecondsRoundingDoes()
    {
        var original = Probe(m => m["streams"]![0]!["start_time"] = "0.083333");

        Assert.Null(Mp4Check.CompareCopy(original, Copy(m => m["streams"]![0]!["start_time"] = "0.083008"), Renamed));
        Assert.Contains("video stream 1 starts at 0.07 s in the copy and 0.083 s in the original", Mp4Check.CompareCopy(original, Copy(m => m["streams"]![0]!["start_time"] = "0.07"), Renamed), StringComparison.Ordinal);
    }

    [Fact]
    public void ASubtitlesFrameCount_IsTheMuxersOwn_AndNotCompared()
        => Assert.Null(Mp4Check.CompareCopy(Probe(), Copy(m => m["streams"]![4]!["nb_frames"] = "13"), Renamed));

    [Fact]
    public void ACopyThatReadsAPacketOrAByteShort_OrAStreamLess_DoesntCheckOut()
    {
        var original = Read(Probe());
        Assert.Contains("video stream 0 of the copy reads 2499 packets (249900 bytes), and of the original 2500 (250000 bytes)", Mp4Check.ComparePackets(original, Read(Copy(), packets: 1)), StringComparison.Ordinal);
        Assert.Contains("audio stream 1 of the copy reads 4700 packets (469999 bytes), and of the original 4700 (470000 bytes)", Mp4Check.ComparePackets(original, Read(Copy(), bytes: 1)), StringComparison.Ordinal);
        Assert.Contains("the copy reads with 4 streams and the original with 5", Mp4Check.ComparePackets(original, Read(Copy()).Where(r => r.Index != 4).ToList()), StringComparison.Ordinal);

        // The chapters' text track (data) is written again by the muxer: left out of both.
        Assert.Null(Mp4Check.ComparePackets(original, Read(Copy()).Where(r => r.Kind != "data").ToList()));
    }

    [Fact]
    public void AnOriginalWhoseTracksReadAsTheirIndexStoresThem_IsNotRefused_EvenWithACoverOrSubtitlesReadShort()
    {
        var probe = Probe(m => m["streams"]!.AsArray().Add(SyntheticMp4.Stream(6, "video", "mjpeg", "jpeg", frames: 2, picture: true)));
        var read = Read(probe).Select(r => r.Kind == "subtitle" || r.Index == 6 ? r with { Packets = r.Packets - 1 } : r).ToList();

        Assert.Null(Mp4Check.ReadRefusal(probe, read));
    }

    [Theory]
    [InlineData(1, "The copy would change how this file's audio is stored: ffmpeg reads 4099 packets of audio track 1, where the file's index has 4700 frames")]
    [InlineData(3, "ffmpeg reads 2524 packets of audio track 3, where the file's index has 3125 frames")]
    [InlineData(0, "The copy would change how this file's video is stored: ffmpeg reads 1899 packets of the video, where the file's index has 2500 frames")]
    public void AnOriginalWithATrackReadOtherThanItsIndexStoresIt_IsRefused(int index, string expected)
    {
        var probe = Probe();
        var refusal = Mp4Check.ReadRefusal(probe, Read(probe).Select(r => r.Index == index ? r with { Packets = r.Packets - 601 } : r).ToList());

        Assert.Equal(Mp4Check.SampleLayout, refusal!.Code);
        Assert.Contains(expected, refusal.Text, StringComparison.Ordinal);
        Assert.EndsWith("Track Names doesn't write into the file. Names can be kept in Jellyfin. Nothing was changed.", refusal.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOriginalWithATrackFfmpegDidntRead_IsRefused()
    {
        var probe = Probe();
        var refusal = Mp4Check.ReadRefusal(probe, Read(probe).Where(r => r.Index != 2).ToList());

        Assert.Contains("ffmpeg doesn't read audio track 2, where the file's index has 3125 frames", refusal!.Text, StringComparison.Ordinal);
    }

    // A file read whole as ffmpeg reads it: each stream's frames as packets of 100 bytes, fewer by the given counts.
    private static List<Mp4PacketRead> Read(Mp4Probe probe, int packets = 0, int bytes = 0)
        => probe.Streams.Select(s => new Mp4PacketRead(s.Index, s.CodecType!, s.Frames!.Value - packets, ((s.Frames!.Value - packets) * 100) - (s.Kind == "audio" && s.Index == 1 ? bytes : 0))).ToList();

    private static MediaBrowser.Model.Entities.MediaStream Clone(MediaBrowser.Model.Entities.MediaStream row, string? codec = null, int? channels = null, string? language = null)
        => new()
        {
            Type = row.Type,
            Index = row.Index,
            Codec = codec ?? row.Codec,
            Channels = channels ?? row.Channels,
            Language = language ?? row.Language,
            Title = row.Title,
            IsDefault = row.IsDefault
        };

    // Sets a dotted path's value (numbers in the disposition and widths as numbers).
    private static void Set(JsonObject model, string field, string value)
    {
        var parts = field.Split('.');
        JsonNode node = model;
        foreach (var part in parts[..^1])
        {
            node = int.TryParse(part, out var i) ? node[i]! : node[part]!;
        }

        var last = parts[^1];
        node[last] = last is "comment" or "default" or "forced" or "width" or "channels" ? JsonValue.Create(int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)) : value;
    }
}
