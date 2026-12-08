using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.Jobs;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// What the MP4 writer keeps and what it refuses, with Jellyfin's real ffmpeg on files each test makes: every sample
/// entry and box the writer counts as kept, kept by a real write (H.264, HEVC, MPEG-4, AV1 and VP9 video; AAC, AC-3,
/// E-AC-3, Opus and FLAC audio; colour, HDR and field boxes added); Dolby Vision profile 8.1 (<c>dvvC</c>) and 5
/// (<c>dvh1</c> with <c>dvcC</c>), HDR metadata and a rotation kept; the iTunes items ffmpeg writes kept; and XMP, an
/// <c>Xtra</c> box, iTunes items ffmpeg drops, CENC encryption and a QuickTime movie named .mp4 refused from the
/// original's boxes, before ffmpeg reads it through, the file as it was. Also: the sample groups and track kinds a copy
/// keeps, and the ones it would lose refused by name; the encoder tag, the one change a copy makes; and a file changed
/// while it is read through refused. Skipped without ffmpeg (<c>TR_FFMPEG_DIR</c>).
/// </summary>
public sealed class Mp4KeptOrRefusedTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";

    // BT.2020 with PQ, limited range; a display of 1000 nits; 1000 and 400 nits of light; progressive.
    private static readonly byte[] Colr = Mp4Tables.MakeBox("colr", "nclx"u8.ToArray(), Mp4Tables.Be((9, 2), (16, 2), (9, 2), (0, 1)));
    private static readonly byte[] Mdcv = Mp4Tables.MakeBox("mdcv", Mp4Tables.Be((8500, 2), (39850, 2), (6550, 2), (2300, 2), (35400, 2), (14600, 2), (15635, 2), (16450, 2), (10000000, 4), (50, 4)));
    private static readonly byte[] Clli = Mp4Tables.MakeBox("clli", Mp4Tables.Be((1000, 2), (400, 2)));
    private static readonly byte[] Fiel = Mp4Tables.MakeBox("fiel", [1, 0]);

    private readonly TempDirectory _temp = new();
    private readonly ITestOutputHelper _output;
    private JobHarness? _harness;

    public Mp4KeptOrRefusedTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private JobHarness H => _harness ??= new JobHarness(new ProbeRunner(), null, RealTools.Ffprobe, new ProbeRunner(), RealTools.Ffmpeg)
    {
        Reprobe = movie => SyntheticMp4.Rows(RealTools.ProbeMp4(movie.Path))
    };

    public void Dispose()
    {
        _harness?.Dispose();
        _temp.Dispose();
    }

    // Every sample entry and box the writer counts as kept (Mp4Check.KnownKept) is in a real copy: the colour, HDR and
    // (where the muxer writes it) field boxes added to the video's entry, every box of the original in the copy but
    // the ones the muxer writes its own way, and ffprobe's side data, codec tags and fields the same.
    [Theory]
    [InlineData("libx264", null, "aac", false)]
    [InlineData("libx264", "avc3", "ac3", false)]
    [InlineData("libx265", "hvc1", "eac3", true)]
    [InlineData("libx265", "hev1", "libopus", true)]
    [InlineData("mpeg4", null, "flac", false)]
    [InlineData("libsvtav1", null, "aac", true)]
    [InlineData("libvpx-vp9", null, "ac3", true)]
    public async Task EveryEntryAndBoxCountedAsKept_IsKeptByARealWrite(string video, string? tag, string audio, bool fiel)
    {
        RealTools.SkipUnlessFfmpeg();
        var source = Make("film.mp4", video, tag == "hvc1" ? ["-tag:v", "hvc1"] : [], audio);
        if (tag == "avc3")
        {
            Mp4Tables.Retag(source, "vide", "avc3");
        }

        Mp4Tables.Insert(source, [.. Colr, .. Mdcv, .. Clli, .. (fiel ? Fiel : [])], "moov", "trak:vide", "mdia", "minf", "stbl", "stsd", "entry");
        var entry = Mp4Tables.EntryOf(source, "vide")!;
        var boxes = Inventory(source);
        Assert.Empty(Mp4Check.NotKnownKept(Mp4Inventory.Read(source, Mp4Layout.Read(source)!)!));
        var movie = Movie(source);
        var before = Probe(movie.Path);

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        Assert.True(done.Outcome == FileJobOutcomes.Written, done.Outcome + ": " + done.Message);
        var after = Probe(movie.Path);
        Assert.Null(Mp4Check.CompareCopy(before, after, new Dictionary<int, (string?, bool)> { [1] = (Ridley, false) }));
        Assert.Null(Mp4Check.CompareBoxes(boxes, Inventory(movie.Path)));
        Assert.Equal(entry, Mp4Tables.EntryOf(movie.Path, "vide"));
        foreach (var box in new[] { "colr", "mdcv", "clli" }.Concat(fiel ? new[] { "fiel" } : []))
        {
            Assert.True(Mp4Tables.BoxAt(movie.Path, "moov", "trak:vide", "mdia", "minf", "stbl", "stsd", "entry", box) is not null, box + " is gone");
        }

        Assert.Contains(after.Streams[0].SideData, d => d.StartsWith("Mastering display metadata", StringComparison.Ordinal));

        // The audio entry's btrt box (ffmpeg writes one for every audio entry), and AAC's and Opus's roll sample group.
        foreach (var path in new[] { source, movie.Path })
        {
            Assert.NotNull(Mp4Tables.BoxAt(path, "moov", "trak:soun", "mdia", "minf", "stbl", "stsd", "entry", "btrt"));
        }

        var roll = boxes.Where(b => b.EndsWith(":roll", StringComparison.Ordinal)).ToList();
        Assert.Equal(audio is "aac" or "libopus" ? 2 : 0, roll.Count);
        Assert.Subset(Inventory(movie.Path).ToHashSet(), roll.ToHashSet());
        _output.WriteLine(entry + ": " + string.Join(", ", after.Streams[0].SideData));
    }

    // Dolby Vision as Jellyfin's ffmpeg keeps it: profile 8.1 (an HEVC entry with a dvvC box, the base layer HDR10)
    // and 8.4 (HLG), and profile 5 (a dvh1 entry with a dvcC box). Written, the entry's type, the configuration box
    // byte for byte and ffprobe's DOVI record kept.
    [Theory]
    [InlineData(8, 1, "hvc1", "smpte2084")]
    [InlineData(8, 1, "dvh1", "smpte2084")]
    [InlineData(8, 1, "dvhe", "smpte2084")]
    [InlineData(8, 4, "hvc1", "arib-std-b67")]
    [InlineData(8, 4, "dvhe", "arib-std-b67")]
    [InlineData(8, 6, "hvc1", "smpte2084")]
    [InlineData(8, 6, "dvh1", "smpte2084")]
    [InlineData(7, 6, "hvc1", "smpte2084")]
    [InlineData(7, 6, "hev1", "smpte2084")]
    [InlineData(7, 6, "dvhe", "smpte2084")]
    [InlineData(5, 0, "dvh1", null)]
    [InlineData(5, 0, "dvhe", null)]
    public async Task DolbyVision_IsKept_ItsEntryAndConfigurationByteForByte(int profile, int compatibility, string entry, string? transfer)
    {
        RealTools.SkipUnlessFfmpeg();
        var source = DolbyVision(profile, compatibility, entry, transfer, out var config);
        var kind = Encoding.Latin1.GetString(config, 4, 4);
        var movie = Movie(source);
        var before = Probe(movie.Path);
        var dovi = before.Streams[0].SideData.Single(d => d.StartsWith("DOVI configuration record", StringComparison.Ordinal));
        Assert.Contains("dv_profile=" + profile, dovi, StringComparison.Ordinal);

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        Assert.True(done.Outcome == FileJobOutcomes.Written, done.Outcome + ": " + done.Message);
        Assert.Equal(entry, Mp4Tables.EntryOf(movie.Path, "vide"));
        Assert.Equal(config, Mp4Tables.BoxAt(movie.Path, "moov", "trak:vide", "mdia", "minf", "stbl", "stsd", "entry", kind));
        Assert.Equal(before.Streams[0].SideData, Probe(movie.Path).Streams[0].SideData);
        _output.WriteLine(dovi);
    }

    // Dolby Vision a copy would lose (Jellyfin's ffmpeg writes the record again only when the base layer's colours
    // match its compatibility id): profile 8.1 without the HDR10 colours, 8.2, and profile 5 in an hvc1 entry. Refused
    // from ffprobe's header read, before ffmpeg reads the file through, the file as it was.
    [Theory]
    [InlineData(8, 1, "hvc1", null)]
    [InlineData(8, 1, "hvc1", "smpte2084", "full")]
    [InlineData(8, 1, "hvc1", "smpte2084", "limited", "bt2020c")]
    [InlineData(8, 4, "hvc1", "arib-std-b67", "full")]
    [InlineData(7, 6, "dvhe", "smpte2084", "full")]
    [InlineData(8, 2, "hvc1", "smpte2084")]
    [InlineData(5, 0, "hvc1", null)]
    public async Task DolbyVisionACopyWouldLose_IsRefused_BeforeItIsReadThrough(int profile, int compatibility, string entry, string? transfer, string range = "limited", string matrix = "bt2020nc")
    {
        RealTools.SkipUnlessFfmpeg();
        var movie = Movie(DolbyVision(profile, compatibility, entry, transfer, out _, range, matrix));
        var sha = Sha(movie.Path);
        var points = new List<string>();
        H.JobRunner.TestPoint = points.Add;

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        _output.WriteLine(done.Message ?? string.Empty);
        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.NotKept), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains($"Dolby Vision profile {profile} (base layer compatibility {compatibility})", done.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("reading", points);
        Assert.Equal(sha, Sha(movie.Path));
    }

    // HDR10 metadata (mdcv, clli) and a rotation (the track header's matrix): written, all three kept.
    [Fact]
    public async Task HdrMetadataAndARotation_AreKept()
    {
        RealTools.SkipUnlessFfmpeg();
        var made = Make("made.mp4", "libx265", ["-tag:v", "hvc1"], "aac");
        var source = Path.Combine(Path.GetDirectoryName(made)!, "film.mp4");
        RealTools.Run(RealTools.Ffmpeg, "-hide_banner", "-loglevel", "error", "-display_rotation", "90", "-i", made, "-map", "0", "-c", "copy", source);
        Mp4Tables.Insert(source, [.. Mdcv, .. Clli], "moov", "trak:vide", "mdia", "minf", "stbl", "stsd", "entry");
        var movie = Movie(source);
        var before = Probe(movie.Path);
        Assert.Equal(
            ["Content light level metadata", "Display Matrix", "Mastering display metadata"],
            before.Streams[0].SideData.Select(d => d.Split(':')[0]).Order(StringComparer.Ordinal));

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        Assert.True(done.Outcome == FileJobOutcomes.Written, done.Outcome + ": " + done.Message);
        Assert.Equal(before.Streams[0].SideData, Probe(movie.Path).Streams[0].SideData);
        var rotation = Probe(movie.Path).Streams[0].SideData.Single(d => d.StartsWith("Display Matrix", StringComparison.Ordinal));
        Assert.Matches("rotation=-?90(;|$)", rotation);
    }

    // The iTunes items ffmpeg writes again (a description and a show's name): written, kept.
    [Fact]
    public async Task ITunesItemsFfmpegWrites_AreKept()
    {
        RealTools.SkipUnlessFfmpeg();
        var source = Make("film.mp4", "libx264", [], "aac");
        Mp4Tables.Insert(source, [.. Mp4Tables.Item("desc", 1, "A test film"u8.ToArray()), .. Mp4Tables.Item("tvsh", 1, "The Show"u8.ToArray())], "moov", "udta", "meta", "ilst");
        var movie = Movie(source);
        Assert.Equal(("A test film", "The Show"), (Probe(movie.Path).Tags["description"], Probe(movie.Path).Tags["show"]));

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        Assert.True(done.Outcome == FileJobOutcomes.Written, done.Outcome + ": " + done.Message);
        var after = Probe(movie.Path);
        Assert.Equal(("A test film", "The Show"), (after.Tags["description"], after.Tags["show"]));
        Assert.NotNull(Mp4Tables.BoxAt(movie.Path, "moov", "udta", "meta", "ilst", "desc"));
    }

    // What a copy made with ffmpeg would lose, or a file it can't copy as it is: refused from the original's boxes and
    // ffprobe's header read, before ffmpeg reads the file through, the file byte for byte as it was and nothing beside it.
    [Theory]
    [InlineData("xmp", Mp4Check.NotKept, "XMP metadata (uuid:be7acfcb97a942e89c71999491e3afac)")]
    [InlineData("xtra", Mp4Check.NotKept, "Windows' file properties: rating, tags (moov/udta/Xtra)")]
    [InlineData("itunes", Mp4Check.NotKept, "the iTunes rating (moov/udta/meta/ilst/rtng); the iTunes catalog id (moov/udta/meta/ilst/cnID); the iTunes item iTunEXTC (moov/udta/meta/ilst/----:com.apple.iTunes:iTunEXTC)")]
    [InlineData("tmpo", Mp4Check.NotKept, "the iTunes tempo (moov/udta/meta/ilst/tmpo)")]
    [InlineData("chan", Mp4Check.NotKept, "a channel layout (moov/trak:soun1/mdia/minf/stbl/stsd/mp4a/chan)")]
    [InlineData("mp3", Mp4Check.NotKept, "MP3 audio stored the QuickTime way (moov/trak:soun1/mdia/minf/stbl/stsd/.mp3)")]
    [InlineData("sv3d", Mp4Check.NotKept, "360-degree video information (moov/trak:vide1/mdia/minf/stbl/stsd/avc1/sv3d), which")]
    [InlineData("loci", Mp4Check.NotKept, "a recording location (moov/udta/loci)")]
    [InlineData("xyz", Mp4Check.NotKept, "a GPS location (moov/udta/©xyz)")]
    [InlineData("gopro", Mp4Check.NotKept, "GoPro camera data (moov/udta/GPMF)")]
    [InlineData("uuid", Mp4Check.NotKept, "vendor data (moov/trak:vide1/uuid)")]
    [InlineData("folw", Mp4Check.NotKept, "a subtitle track's link to the track it follows (moov/trak:sbtl1/tref/folw)")]
    [InlineData("cenc", Mp4Check.Encrypted, "encrypted")]
    [InlineData("quicktime", Mp4Check.NotMp4, "QuickTime movie")]
    public async Task WhatACopyWouldLose_IsRefused_FromTheOriginalsBoxes_BeforeItIsReadThrough(string what, string code, string words)
    {
        RealTools.SkipUnlessFfmpeg();
        var source = what switch
        {
            "cenc" => Make("film.mp4", "libx264", ["-encryption_scheme", "cenc-aes-ctr", "-encryption_key", "76a6c65c5ea762046bd749a2e632ccbb", "-encryption_kid", "a7e61c373e219033c21091fa607bf3b8"], "aac"),
            "quicktime" => Make("film.mp4", "libx264", ["-f", "mov"], "aac"),
            "mp3" => Make("film.mp4", "libx264", [], "libmp3lame"),
            _ => Make("film.mp4", "libx264", [], "aac")
        };
        switch (what)
        {
            case "xmp":
                Mp4Tables.Append(source, Mp4Tables.MakeBox("uuid", Convert.FromHexString(Mp4Inventory.XmpUuid), "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"/>"u8.ToArray()));
                break;
            case "xtra":
                Mp4Tables.Insert(source, Mp4Tables.MakeBox("Xtra", Mp4Tables.Be((26, 4), (11, 4)), "WM/SharedUserRating"u8.ToArray(), Mp4Tables.Be((1, 4), (12, 4), (19, 2), (99, 4))), "moov", "udta");
                break;
            case "itunes":
                Mp4Tables.Insert(source, [.. Mp4Tables.Item("rtng", 21, [1]), .. Mp4Tables.Item("cnID", 21, Mp4Tables.Be((12345, 4))), .. Mp4Tables.FreeForm("com.apple.iTunes", "iTunEXTC", "mpaa|R|400|")], "moov", "udta", "meta", "ilst");
                break;
            case "tmpo":
                Mp4Tables.Insert(source, Mp4Tables.Item("tmpo", 21, Mp4Tables.Be((120, 2))), "moov", "udta", "meta", "ilst");
                break;
            case "chan":
                // Stereo, by its layout tag (kAudioChannelLayoutTag_Stereo).
                Mp4Tables.Insert(source, Mp4Tables.MakeBox("chan", Mp4Tables.Be((0, 4), (101 << 16 | 2, 4), (0, 4), (0, 4))), "moov", "trak:soun", "mdia", "minf", "stbl", "stsd", "entry");
                break;
            case "mp3":
                Mp4Tables.Retag(source, "soun", ".mp3");
                break;
            case "sv3d":
                Mp4Tables.Insert(source, Mp4Tables.MakeBox("sv3d", Mp4Tables.MakeBox("svhd", Mp4Tables.Be((0, 4)), [0]), Mp4Tables.MakeBox("proj", Mp4Tables.MakeBox("prhd", Mp4Tables.Be((0, 4), (0, 4), (0, 4), (0, 4))), Mp4Tables.MakeBox("equi", Mp4Tables.Be((0, 4), (0, 4), (0, 4), (0, 4), (0, 4))))), "moov", "trak:vide", "mdia", "minf", "stbl", "stsd", "entry");
                break;
            case "loci":
                Mp4Tables.Insert(source, Mp4Tables.MakeBox("loci", Mp4Tables.Be((0, 4), (0x15c7, 2)), "Rome\0"u8.ToArray(), [0], Mp4Tables.Be((12 << 16, 4), (41 << 16, 4), (0, 4)), "earth\0\0"u8.ToArray()), "moov", "udta");
                break;
            case "xyz":
                Mp4Tables.Insert(source, Mp4Tables.MakeBox("©xyz", Mp4Tables.Be((18, 2), (0x15c7, 2)), "+41.9028+012.4964/"u8.ToArray()), "moov", "udta");
                break;
            case "gopro":
                Mp4Tables.Insert(source, Mp4Tables.MakeBox("GPMF", Mp4Tables.Be((0, 4))), "moov", "udta");
                break;
            case "uuid":
                Mp4Tables.Insert(source, Mp4Tables.MakeBox("uuid", Convert.FromHexString("0123456789abcdef0123456789abcdef"), [1, 2, 3]), "moov", "trak:vide");
                break;
            case "folw":
                Mp4Tables.Insert(source, Mp4Tables.MakeBox("tref", Mp4Tables.MakeBox("folw", Mp4Tables.Be((2, 4)))), "moov", "trak:sbtl");
                break;
        }

        var movie = Movie(source);
        var sha = Sha(movie.Path);
        var points = new List<string>();
        H.JobRunner.TestPoint = points.Add;

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        _output.WriteLine(done.Message ?? string.Empty);
        Assert.Equal((FileJobOutcomes.Refused, code), (done.Outcome, done.Refusals.First().Code));
        Assert.Contains(words, done.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reading", points);
        Assert.Equal(sha, Sha(movie.Path));
        Assert.Equal([Path.GetFileName(movie.Path)], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
    }

    // A sample group the muxer doesn't write again (only AAC's and Opus's roll group is): refused by its grouping type
    // before ffmpeg reads the file through, the file as it was.
    [Theory]
    [InlineData("rap ", "rap")]
    [InlineData("sync", "sync")]
    [InlineData("tele", "tele")]
    [InlineData("roll", "roll")]
    public async Task ASampleGroupACopyWouldLose_IsRefused_ByItsType_BeforeItIsReadThrough(string grouping, string named)
    {
        RealTools.SkipUnlessFfmpeg();
        var source = Make("film.mp4", "libx264", [], "aac");
        var type = Encoding.Latin1.GetBytes(grouping);
        var sgpd = Mp4Tables.MakeBox("sgpd", Mp4Tables.Be((0x01000000, 4)), type, Mp4Tables.Be((1, 4), (1, 4)), [0x80]);
        var sbgp = Mp4Tables.MakeBox("sbgp", Mp4Tables.Be((0, 4)), type, Mp4Tables.Be((1, 4), (50, 4), (1, 4)));
        Mp4Tables.Insert(source, [.. sgpd, .. sbgp], "moov", "trak:vide", "mdia", "minf", "stbl");
        var movie = Movie(source);
        var sha = Sha(movie.Path);
        var points = new List<string>();
        H.JobRunner.TestPoint = points.Add;

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        _output.WriteLine(done.Message ?? string.Empty);
        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.NotKept), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("a sample group of type '" + named + "' (moov/trak:vide1/mdia/minf/stbl/sgpd:" + grouping + ")", done.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("reading", points);
        Assert.Equal(sha, Sha(movie.Path));
    }

    // A track's kind (a DASH role) the muxer reads into a disposition and writes again: written, the kind box kept with
    // its value, and the disposition the same.
    [Theory]
    [InlineData("soun", "commentary")]
    [InlineData("soun", "dub")]
    [InlineData("soun", "description")]
    [InlineData("sbtl", "caption")]
    [InlineData("sbtl", "forced-subtitle")]
    public async Task ATrackKindTheMuxerWritesAgain_IsKept(string handler, string value)
    {
        RealTools.SkipUnlessFfmpeg();
        var source = Make("film.mp4", "libx264", [], "aac");
        Mp4Tables.Insert(source, Mp4Tables.MakeBox("udta", Kind("urn:mpeg:dash:role:2011", value)), "moov", "trak:" + handler);
        var path = "moov/trak:" + handler + "1/udta/kind:urn:mpeg:dash:role:2011=" + value;
        Assert.Contains(path, Inventory(source));
        Assert.Empty(Mp4Check.NotKnownKept(Mp4Inventory.Read(source, Mp4Layout.Read(source)!)!));
        var movie = Movie(source);
        var before = Probe(movie.Path);

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        Assert.True(done.Outcome == FileJobOutcomes.Written, done.Outcome + ": " + done.Message);
        Assert.Contains(path, Inventory(movie.Path));
        var after = Probe(movie.Path);
        for (var i = 0; i < before.Streams.Count; i++)
        {
            Assert.Equal(before.Streams[i].Disposition, after.Streams[i].Disposition);
        }
    }

    // A track's kind the muxer drops or writes otherwise: refused, naming the value, before ffmpeg reads the file
    // through, the file as it was.
    [Theory]
    [InlineData("soun", "urn:mpeg:dash:role:2011", "supplementary")]
    [InlineData("soun", "urn:mpeg:dash:role:2011", "descriptions")]
    [InlineData("sbtl", "urn:mpeg:dash:role:2011", "captions")]
    [InlineData("soun", "urn:tva:metadata:cs:AudioPurposeCS:2007", "1")]
    public async Task ATrackKindACopyWouldLose_IsRefused_ByItsValue_BeforeItIsReadThrough(string handler, string scheme, string value)
    {
        RealTools.SkipUnlessFfmpeg();
        var source = Make("film.mp4", "libx264", [], "aac");
        Mp4Tables.Insert(source, Mp4Tables.MakeBox("udta", Kind(scheme, value)), "moov", "trak:" + handler);
        var movie = Movie(source);
        var sha = Sha(movie.Path);
        var points = new List<string>();
        H.JobRunner.TestPoint = points.Add;

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        _output.WriteLine(done.Message ?? string.Empty);
        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.NotKept), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("the track role '" + value + "' (in the scheme " + scheme + ")", done.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("reading", points);
        Assert.Equal(sha, Sha(movie.Path));
    }

    // The encoder tag (another program's: HandBrake's, say) is the one thing a copy changes besides the names: ffmpeg
    // writes its own (Lavf...). The rename dialog says so before, the history line after.
    [Fact]
    public async Task TheEncoderTag_IsReplacedByFfmpegs_AndTheDialogAndHistorySaySo()
    {
        RealTools.SkipUnlessFfmpeg();
        var source = Make("film.mp4", "libx264", [], "aac");
        var lavf = Probe(source).Tags["encoder"];
        Assert.StartsWith("Lavf", lavf, StringComparison.Ordinal);
        var stamp = "HandBrake 1.7.3 2024022300"[..lavf.Length];
        var bytes = await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken);
        Encoding.Latin1.GetBytes(stamp).CopyTo(bytes, bytes.AsSpan().IndexOf(Encoding.Latin1.GetBytes(lavf)));
        await File.WriteAllBytesAsync(source, bytes, TestContext.Current.CancellationToken);
        var movie = Movie(source);
        Assert.Equal(stamp, Probe(movie.Path).Tags["encoder"]);
        Assert.Equal(stamp, (await H.Check.CheckAsync(movie, TestContext.Current.CancellationToken)).EncoderTag);

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        Assert.True(done.Outcome == FileJobOutcomes.Written, done.Outcome + ": " + done.Message);
        var now = Probe(movie.Path).Tags["encoder"];
        Assert.StartsWith("Lavf", now, StringComparison.Ordinal);
        Assert.Equal((stamp, now), (done.Mp4!.EncoderBefore, done.Mp4.EncoderAfter));
        var line = H.Fixture.History.Find(done.HistoryIds.Single())!;
        Assert.Contains("The file's \"encoder\" tag now says " + now + " instead of " + stamp + ": the copy is made with ffmpeg", line.Detail, StringComparison.Ordinal);
        Assert.StartsWith("Lavf", (await H.Check.CheckAsync(movie, TestContext.Current.CancellationToken)).EncoderTag, StringComparison.Ordinal);
    }

    // The file changes while it is read through (another program fills a tagger's padding with what a copy drops,
    // Windows' Xtra box, the file's size the same): refused, nothing copied, the change kept.
    [Fact]
    public async Task AChangeDuringTheReadThrough_IsRefused_NothingCopied()
    {
        RealTools.SkipUnlessFfmpeg();
        var source = Make("film.mp4", "libx264", [], "aac");
        var xtra = Mp4Tables.MakeBox("Xtra", Mp4Tables.Be((26, 4), (11, 4)), "WM/SharedUserRating"u8.ToArray(), Mp4Tables.Be((1, 4), (12, 4), (19, 2), (99, 4)));
        var free = Mp4Tables.MakeBox("free", new byte[xtra.Length - 8]);
        Mp4Tables.Insert(source, free, "moov", "udta");
        var movie = Movie(source);
        var points = new List<string>();
        H.JobRunner.TestPoint = p =>
        {
            points.Add(p);
            if (p == "read")
            {
                var at = File.ReadAllBytes(movie.Path).AsSpan().IndexOf(free);
                Assert.True(at > 0);
                using var stream = new FileStream(movie.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                stream.Position = at;
                stream.Write(xtra);
            }
        };

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        _output.WriteLine(done.Message ?? string.Empty);
        Assert.Equal((FileJobOutcomes.Refused, FileRefusals.FileChanged), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("The file changed while it was being read", done.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("writing-saved", points);
        Assert.Contains("Xtra", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(movie.Path, TestContext.Current.CancellationToken)), StringComparison.Ordinal);
        Assert.Equal([Path.GetFileName(movie.Path)], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
    }

    // The file changes during the copy (after the read through): the checked copy is deleted before the swap and the
    // job refused, the change kept.
    [Fact]
    public async Task AChangeDuringTheCopy_IsRefused_BeforeTheSwap_TheCopyDeleted()
    {
        RealTools.SkipUnlessFfmpeg();
        var source = Make("film.mp4", "libx264", [], "aac");
        var movie = Movie(source);
        H.JobRunner.TestPoint = p =>
        {
            if (p == "checked")
            {
                File.SetLastWriteTimeUtc(movie.Path, File.GetLastWriteTimeUtc(movie.Path).AddSeconds(-5));
            }
        };

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        _output.WriteLine(done.Message ?? string.Empty);
        Assert.Equal((FileJobOutcomes.Refused, FileRefusals.FileChanged), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("The checked copy was deleted.", done.Message, StringComparison.Ordinal);
        Assert.NotEqual(FileJobState.NeedsAttention, done.State);
        Assert.Equal([Path.GetFileName(movie.Path)], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
    }

    // A track's kind box: a scheme and a value, each ended by a zero.
    private static byte[] Kind(string scheme, string value)
        => Mp4Tables.MakeBox("kind", Mp4Tables.Be((0, 4)), Encoding.UTF8.GetBytes(scheme + "\0"), Encoding.UTF8.GetBytes(value + "\0"));

    // A Dolby Vision film: 10-bit HEVC whose base layer has BT.2020 colours with the given transfer (none: no colours),
    // its entry of the given type with the configuration box added.
    private string DolbyVision(int profile, int compatibility, string entry, string? transfer, out byte[] config, string range = "limited", string matrix = "bt2020nc")
    {
        var colours = transfer is null ? string.Empty : ":colorprim=bt2020:colormatrix=" + matrix + ":transfer=" + transfer + ":range=" + range;
        var source = Make("film.mp4", "libx265", ["-pix_fmt", "yuv420p10le", "-tag:v", "hvc1", "-x265-params", "log-level=error" + colours], "aac");
        if (entry != "hvc1")
        {
            Mp4Tables.Retag(source, "vide", entry);
        }

        config = Mp4Tables.DolbyVision(profile, compatibility);
        Mp4Tables.Insert(source, config, "moov", "trak:vide", "mdia", "minf", "stbl", "stsd", "entry");
        return source;
    }

    private static Mp4Probe Probe(string path) => Mp4Probe.Parse(RealTools.ProbeMp4(path).ToJsonString())!;

    private static IReadOnlyList<string> Inventory(string path) => Mp4Inventory.Read(path, Mp4Layout.Read(path)!)!.Boxes;

    private static string Sha(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    // Two seconds of video in the given codec, a sine in the given audio codec, and an English mov_text subtitle.
    private string Make(string name, string video, string[] more, string audio)
    {
        var folder = _temp.Combine("made");
        Directory.CreateDirectory(folder);
        var srt = Path.Combine(folder, "subs.srt");
        File.WriteAllText(srt, "1\n00:00:00,500 --> 00:00:01,500\nHello\n");
        var path = Path.Combine(folder, name);
        var codec = video switch
        {
            "libx264" => ["-c:v", "libx264", "-preset", "ultrafast"],
            "libx265" => ["-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "log-level=error"],
            "libvpx-vp9" => ["-c:v", "libvpx-vp9", "-deadline", "realtime"],
            "libsvtav1" => ["-c:v", "libsvtav1", "-svtav1-params", "log-level=0"],
            _ => new[] { "-c:v", video }
        };
        RealTools.Run(
            RealTools.Ffmpeg,
            [
                "-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=2",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2",
                "-i", srt,
                "-map", "0", "-map", "1", "-map", "2", .. codec, "-c:a", audio, "-c:s", "mov_text",
                "-metadata", "title=Gladiator", "-metadata:s:a:0", "language=eng", "-metadata:s:s:0", "language=eng",
                .. more, path
            ]);
        return path;
    }

    private Movie Movie(string source, string name = "Film")
    {
        var model = RealTools.ProbeMp4(source);
        return H.AddMp4Movie(name, model, source, SyntheticMp4.Rows(model), Path.GetExtension(source));
    }
}
