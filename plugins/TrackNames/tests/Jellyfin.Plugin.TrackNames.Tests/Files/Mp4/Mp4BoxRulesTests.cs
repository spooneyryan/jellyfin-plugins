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
/// The rules that keep a write from losing anything: the boxes a copy made with ffmpeg is known to keep (proved on real
/// files by <see cref="Mp4KeptOrRefusedTests"/>), the box check of the copy, the side data, colours and field order
/// compared, Dolby Vision kept only where Jellyfin's ffmpeg writes it again, and each job's own names for its copy and
/// backup, which the library ignores.
/// </summary>
public sealed class Mp4BoxRulesTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("ftyp", true)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/stsd/hvc1/dvvC", true)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/stsd/dvh1/dvcC", true)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/stsd/av01/fiel", true)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/stsd/vp09/vpcC", true)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/stsd/avc1/colr", true)]
    [InlineData("moov/trak:soun2/mdia/minf/stbl/stsd/ec-3/dec3", true)]
    [InlineData("moov/udta/meta/ilst/©nam", true)]
    [InlineData("moov/udta/meta/ilst/desc", true)]
    [InlineData("moov/udta/meta/ilst/rtng", false)]
    [InlineData("moov/udta/meta/ilst/cnID", false)]
    [InlineData("moov/udta/meta/ilst/----:com.apple.iTunes:iTunEXTC", false)]
    [InlineData("moov/udta/Xtra", false)]
    [InlineData("moov/udta/©swr", false)]
    [InlineData("uuid:be7acfcb97a942e89c71999491e3afac", false)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/stsd/avc1/fiel", false)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/stsd/mp4v/fiel", false)]
    [InlineData("moov/trak:soun2/mdia/minf/stbl/stsd/mp4a/chan", false)]
    [InlineData("moov/trak:soun2/mdia/minf/stbl/stsd/mp4a/wave", false)]
    [InlineData("moov/trak:soun2/mdia/minf/stbl/stsd/ipcm", false)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/stsd/encv", false)]
    [InlineData("moov/trak:vide1/mdia/minf/hdlr", false)]
    [InlineData("moov/meta", false)]
    [InlineData("moov/udta/meta/ilst/tmpo", false)]
    [InlineData("moov/trak:soun2/mdia/minf/stbl/sgpd:roll", true)]
    [InlineData("moov/trak:soun2/mdia/minf/stbl/sbgp:roll", true)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/sgpd:rap ", false)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/sbgp:sync", false)]
    [InlineData("moov/trak:vide1/mdia/minf/stbl/sgpd", false)]
    [InlineData("moov/trak:soun2/udta/kind:urn:mpeg:dash:role:2011=commentary", true)]
    [InlineData("moov/trak:soun2/udta/kind:urn:mpeg:dash:role:2011=dub", true)]
    [InlineData("moov/trak:soun2/udta/kind:urn:mpeg:dash:role:2011=description", true)]
    [InlineData("moov/trak:sbtl3/udta/kind:urn:mpeg:dash:role:2011=caption", true)]
    [InlineData("moov/trak:sbtl3/udta/kind:urn:mpeg:dash:role:2011=forced-subtitle", true)]
    [InlineData("moov/trak:soun2/udta/kind:urn:mpeg:dash:role:2011=supplementary", false)]
    [InlineData("moov/trak:sbtl3/udta/kind:urn:mpeg:dash:role:2011=captions", false)]
    [InlineData("moov/trak:soun2/udta/kind:urn:tva:metadata:cs:AudioPurposeCS:2007=1", false)]
    [InlineData("moov/trak:soun2/udta/kind", false)]
    public void ABox_IsKnownKept_OnlyWhenARealCopyKeepsIt(string path, bool kept)
        => Assert.Equal(kept, Mp4Check.KnownKept(path));

    [Fact]
    public void TheCopysBoxes_LackingOneOfTheOriginals_AreRefused_ButNotTheOnesTheMuxerWritesItsOwnWay()
    {
        string[] original =
        [
            "ftyp", "free", "mdat", "moov", "moov/iods", "moov/udta", "moov/udta/chpl", "moov/udta/meta/ilst/©too",
            "moov/trak:vide1/edts/elst", "moov/trak:vide1/mdia/minf/stbl/sdtp", "moov/trak:soun2/udta/name",
            "moov/trak:vide1/mdia/minf/stbl/stsd/hvc1/dvvC", "moov/udta/meta/ilst/©nam",
            "moov/trak:soun2/udta/kind:urn:mpeg:dash:role:2011=commentary"
        ];

        Assert.Null(Mp4Check.CompareBoxes(original, ["ftyp", "mdat", "moov", "moov/udta", "moov/trak:vide1/mdia/minf/stbl/stsd/hvc1/dvvC", "moov/udta/meta/ilst/©nam"]));
        var lost = Mp4Check.CompareBoxes(original, ["ftyp", "mdat", "moov", "moov/udta"]);
        Assert.Equal("the copy lacks the box moov/trak:vide1/mdia/minf/stbl/stsd/hvc1/dvvC; the iTunes item ©nam (moov/udta/meta/ilst/©nam)", lost);
    }

    // The sample groups and track kinds a copy keeps are compared by their type and value: one the copy lacks is named.
    [Fact]
    public void TheCopysSampleGroupsAndKinds_AreCompared_ByTypeAndValue()
    {
        string[] original =
        [
            "moov", "moov/trak:soun2/mdia/minf/stbl/sgpd:roll", "moov/trak:soun2/mdia/minf/stbl/sbgp:roll",
            "moov/trak:soun2/udta", "moov/trak:soun2/udta/kind:urn:mpeg:dash:role:2011=dub"
        ];

        Assert.Null(Mp4Check.CompareBoxes(original, original));
        var lost = Mp4Check.CompareBoxes(original, ["moov", "moov/trak:soun2/mdia/minf/stbl/sbgp:roll", "moov/trak:soun2/udta/kind:urn:mpeg:dash:role:2011=commentary"]);
        Assert.Equal(
            "the copy lacks a sample group of type 'roll' (moov/trak:soun2/mdia/minf/stbl/sgpd:roll); the track role 'dub' (in the scheme urn:mpeg:dash:role:2011) (moov/trak:soun2/udta/kind:urn:mpeg:dash:role:2011=dub)",
            lost);
    }

    [Theory]
    [InlineData("side_data_list", "DOVI configuration record")]
    [InlineData("color_primaries", "colour")]
    [InlineData("field_order", "field order")]
    public void TheCopysSideDataColoursAndFieldOrder_AreCompared(string field, string named)
    {
        static JsonNode Value(string field) => field switch
        {
            "side_data_list" => new JsonArray(new JsonObject { ["side_data_type"] = "DOVI configuration record", ["dv_profile"] = 8, ["dv_bl_signal_compatibility_id"] = 1 }),
            "color_primaries" => "bt2020",
            _ => "tt"
        };
        var original = Probe(m => m["streams"]![0]![field] = Value(field));

        Assert.Null(Mp4Check.CompareCopy(original, Probe(m => m["streams"]![0]![field] = Value(field)), new Dictionary<int, (string?, bool)>()));
        var differs = Mp4Check.CompareCopy(original, Probe(), new Dictionary<int, (string?, bool)>());
        Assert.NotNull(differs);
        Assert.Contains(named, differs, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(5, 0, "dvh1", null, true)]
    [InlineData(5, 0, "dvhe", null, true)]
    [InlineData(5, 0, "dvhe", "smpte2084", true, "pc")]
    [InlineData(5, 0, "hvc1", null, false)]
    [InlineData(8, 1, "hvc1", "smpte2084", true)]
    [InlineData(8, 1, "hev1", "smpte2084", true)]
    [InlineData(8, 1, "dvh1", "smpte2084", true)]
    [InlineData(8, 1, "dvhe", "smpte2084", true)]
    [InlineData(8, 1, "hvc1", "smpte2084", false, "pc")]
    [InlineData(8, 1, "hvc1", "smpte2084", false, "tv", "bt2020c")]
    [InlineData(8, 1, "hvc1", null, false)]
    [InlineData(8, 1, "hvc1", "arib-std-b67", false)]
    [InlineData(8, 4, "hvc1", "arib-std-b67", true)]
    [InlineData(8, 4, "dvhe", "arib-std-b67", true)]
    [InlineData(8, 4, "hvc1", "arib-std-b67", false, "pc")]
    [InlineData(8, 6, "hvc1", "smpte2084", true)]
    [InlineData(8, 2, "hvc1", "bt709", false)]
    [InlineData(7, 6, "dvh1", "smpte2084", true)]
    [InlineData(7, 6, "dvhe", "smpte2084", true)]
    [InlineData(7, 6, "hvc1", "smpte2084", true)]
    [InlineData(7, 6, "hev1", "smpte2084", true)]
    [InlineData(7, 6, "dvh1", "smpte2084", false, "pc")]
    [InlineData(10, 1, "av01", "smpte2084", false)]
    public void DolbyVision_IsCountedAsKept_OnlyWhereJellyfinsFfmpegWritesItAgain(int profile, int compatibility, string tag, string? transfer, bool kept, string range = "tv", string space = "bt2020nc")
    {
        var probe = Probe(m =>
        {
            var video = m["streams"]![0]!;
            video["codec_tag_string"] = tag;
            video["side_data_list"] = new JsonArray(new JsonObject
            {
                ["side_data_type"] = "DOVI configuration record",
                ["dv_profile"] = profile,
                ["dv_bl_signal_compatibility_id"] = compatibility
            });
            if (transfer is not null)
            {
                (video["color_range"], video["color_primaries"], video["color_transfer"], video["color_space"]) = (range, "bt2020", transfer, space);
            }
        });

        Assert.Equal((profile, compatibility), Mp4Check.DolbyVisionOf(probe.Streams[0]));
        Assert.Equal(kept, Mp4Check.DolbyVisionKept(probe.Streams[0], (profile, compatibility)));
        var path = _temp.Combine(Guid.NewGuid().ToString("N") + ".mp4");
        SyntheticMp4.Write(path, SyntheticMp4.Gladiator());
        var refusals = Mp4Check.Refusals(probe, Mp4Layout.Read(path)!);
        Assert.Equal(kept, !refusals.Any(r => r.Code == Mp4Check.NotKept && r.Text.Contains("Dolby Vision", StringComparison.Ordinal)));
    }

    [Fact]
    public void EachJob_HasItsOwnNames_ForItsCopyAndBackup_WhichTheLibraryIgnores()
    {
        var folder = _temp.Combine("m");
        Directory.CreateDirectory(folder);
        var (mp4, m4v) = (Path.Combine(folder, "Movie.mp4"), Path.Combine(folder, "Movie.m4v"));
        var (a, b) = (Guid.Parse("0123abcd-0000-0000-0000-000000000000"), Guid.Parse("89ef4567-0000-0000-0000-000000000000"));

        Assert.Equal(Path.Combine(folder, "Movie.tntmp-0123abcd.mp4"), Mp4Swap.TempOf(mp4, a));
        Assert.Equal(mp4 + ".tnbak-0123abcd", Mp4Swap.BackupOf(mp4, a));
        Assert.NotEqual(Mp4Swap.BackupOf(mp4, a), Mp4Swap.BackupOf(mp4, b));
        Assert.NotEqual(Mp4Swap.BackupOf(mp4, a), Mp4Swap.BackupOf(m4v, a));
        foreach (var name in new[] { Mp4Swap.TempOf(mp4, a), Mp4Swap.BackupOf(mp4, a), Mp4Swap.TempOf(m4v, b), Mp4Swap.BackupOf(m4v, b), Mp4Swap.TempOf(mp4), Mp4Swap.BackupOf(mp4) })
        {
            Assert.True(Mp4Swap.IsOwnName(name), name);
        }

        Assert.False(Mp4Swap.IsOwnName(mp4));
        Assert.False(Mp4Swap.IsOwnName(Path.Combine(folder, "Movie.tnbak-notahex.mp4")));

        // Leftovers are a file's own: any job's and the names before 0.12.16; another file's aren't.
        File.WriteAllText(Mp4Swap.BackupOf(m4v, b), "m4v's");
        Assert.Empty(Mp4Swap.LeftoversOf(mp4));
        File.WriteAllText(Mp4Swap.TempOf(mp4, a), "copy");
        File.WriteAllText(Mp4Swap.BackupOf(mp4), "legacy");
        Assert.Equal(
            new[] { Mp4Swap.BackupOf(mp4), Mp4Swap.TempOf(mp4, a) }.Order(StringComparer.Ordinal),
            Mp4Swap.LeftoversOf(mp4).Order(StringComparer.Ordinal));
        Assert.Equal(
            new[] { Mp4Swap.BackupOf(m4v, b), Mp4Swap.BackupOf(m4v) }.Order(StringComparer.Ordinal),
            Mp4Swap.LeftoversOf(m4v).Order(StringComparer.Ordinal));
    }

    private static Mp4Probe Probe(Action<JsonObject>? change = null)
    {
        var model = SyntheticMp4.Gladiator();
        change?.Invoke(model);
        return Mp4Probe.Parse(model.ToJsonString())!;
    }
}
