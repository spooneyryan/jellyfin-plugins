using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.Tests.Jobs;
using MediaBrowser.Model.IO;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files.Mp4;

/// <summary>
/// The MP4 layout (top-level boxes): the index first or not, a fragmented file, a file that isn't an MP4; the
/// fingerprint that tells the original from the copy; the swap's own names, which Jellyfin's library never takes; and
/// the copy's time limits, time estimate and free space.
/// </summary>
public sealed class Mp4LayoutTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheIndexFirst_IsTold_FromTheBoxesOrder(bool fastStart)
    {
        var path = _temp.Combine("a.mp4");
        SyntheticMp4.Write(path, SyntheticMp4.Gladiator(), fastStart: fastStart);

        var layout = Mp4Layout.Read(path)!;

        Assert.Equal(fastStart, layout.FastStart);
        Assert.Equal(["ftyp", fastStart ? "moov" : "mdat", fastStart ? "mdat" : "moov"], layout.Boxes.Select(b => b.Type));
        Assert.True(layout.HasIndex);
        Assert.False(layout.Fragmented);
    }

    [Fact]
    public void AFragmentedFile_AndAFileThatIsntAnMp4_AreTold()
    {
        var fragmented = _temp.Combine("f.mp4");
        SyntheticMp4.Write(fragmented, SyntheticMp4.Gladiator(), extraBoxes: ["moof", "mdat"]);
        Assert.True(Mp4Layout.Read(fragmented)!.Fragmented);

        var mkv = _temp.Combine("a.mp4");
        File.WriteAllBytes(mkv, [0x1A, 0x45, 0xDF, 0xA3, 0, 0, 0, 0, 0, 0]);
        Assert.Null(Mp4Layout.Read(mkv));
        Assert.Null(Mp4Layout.Fingerprint(mkv));

        var cut = _temp.Combine("cut.mp4");
        SyntheticMp4.Write(cut, SyntheticMp4.Gladiator());
        using (var stream = new FileStream(cut, FileMode.Open))
        {
            stream.SetLength(stream.Length - 10);
        }

        Assert.Null(Mp4Layout.Read(cut));
    }

    [Fact]
    public void TheFingerprint_IsTheSameForTheSameBytes_AndDiffersForACopyWithAnotherName()
    {
        var model = SyntheticMp4.Gladiator();
        var a = _temp.Combine("a.mp4");
        var b = _temp.Combine("b.mp4");
        SyntheticMp4.Write(a, model);
        File.Copy(a, b);
        Assert.Equal(Mp4Layout.Fingerprint(a), Mp4Layout.Fingerprint(b));

        model["streams"]![2]!["tags"]!["title"] = "Commentary";
        SyntheticMp4.Write(b, model);
        Assert.NotEqual(Mp4Layout.Fingerprint(a), Mp4Layout.Fingerprint(b));
        Assert.StartsWith("sha256:", Mp4Layout.Fingerprint(a), StringComparison.Ordinal);
    }

    [Fact]
    public void TheFingerprint_SeesTheMediaDatasEnds()
    {
        var a = _temp.Combine("a.mp4");
        SyntheticMp4.Write(a, SyntheticMp4.Gladiator());
        var before = Mp4Layout.Fingerprint(a);
        using (var stream = new FileStream(a, FileMode.Open))
        {
            var mdat = Mp4Layout.Read(stream)!.Boxes.Single(x => x.Type == "mdat");
            stream.Position = mdat.Offset + mdat.Size - 1;
            stream.WriteByte(0x55);
        }

        Assert.NotEqual(before, Mp4Layout.Fingerprint(a));
    }

    [Theory]
    [InlineData(@"C:\m\Gladiator (2000).tntmp.mp4", true)]
    [InlineData(@"C:\m\Gladiator (2000).TNTMP.M4V", true)]
    [InlineData(@"C:\m\Gladiator (2000).tnbak", true)]
    [InlineData(@"C:\m\Gladiator (2000).tntmp-0123abcd.mp4", true)]
    [InlineData(@"C:\m\Gladiator (2000).tntmp-0123ABCD.m4v", true)]
    [InlineData(@"C:\m\Gladiator (2000).mp4.tnbak-0123abcd", true)]
    [InlineData(@"C:\m\Gladiator (2000).tntmp-0123abc.mp4", false)]
    [InlineData(@"C:\m\Gladiator (2000).tntmp-0123abcd.mkv", false)]
    [InlineData(@"C:\m\Gladiator (2000).mp4.tnbak-0123abcd.mp4", false)]
    [InlineData(@"C:\m\Gladiator (2000).mp4", false)]
    [InlineData(@"C:\m\Gladiator.tntmp (2000).mp4", false)]
    [InlineData(@"C:\m\Gladiator (2000).tntmp.mkv", false)]
    public void TheSwapsOwnNames_AreKnown_AndJellyfinsLibraryIgnoresThem(string path, bool own)
    {
        Assert.Equal(own, Mp4Swap.IsOwnName(path));
        var rule = new TrackNamesIgnoreRule();
        Assert.Equal(own, rule.ShouldIgnore(new FileSystemMetadata { FullName = path, Name = Path.GetFileName(path), IsDirectory = false }, null));
        Assert.False(rule.ShouldIgnore(new FileSystemMetadata { FullName = path, Name = Path.GetFileName(path), IsDirectory = true }, null));
    }

    [Fact]
    public void TheCopysAndBackupsNames_AreBesideTheFile()
    {
        var path = Path.Combine("C:", "m", "Gladiator (2000).m4v");
        Assert.Equal(Path.Combine("C:", "m", "Gladiator (2000).tntmp.m4v"), Mp4Swap.TempOf(path));
        Assert.Equal(Path.Combine("C:", "m", "Gladiator (2000).tnbak"), Mp4Swap.BackupOf(path));
    }

    [Fact]
    public void TheSpaceNeeded_IsTheSizeAndOnePercent_AndAGibibyte()
    {
        Assert.Equal((1L << 30) + 0, FileWriteCheck.SpaceNeeded(0));
        Assert.Equal(1010L + (1L << 30), FileWriteCheck.SpaceNeeded(1000));
        Assert.Equal(30_300_000_000L + (1L << 30), FileWriteCheck.SpaceNeeded(30_000_000_000));
    }

    [Fact]
    public void TheTimeLimits_GrowWithTheSize_AndTheEstimate_IsTenToTwentyMinutesFor30Gb()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), Mp4Tools.CopyLimit(0, false));
        Assert.Equal(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(6000), Mp4Tools.CopyLimit(30_000L * 1024 * 1024, false));
        Assert.Equal(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(12000), Mp4Tools.CopyLimit(30_000L * 1024 * 1024, true));
        Assert.Equal(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(3000), Mp4Tools.ReadLimit(30_000L * 1024 * 1024));

        // The original read, the copy (read and write), the copy read: 4 passes over the file at 100 to 200 MB/s.
        var (low, high) = Mp4Tools.Estimate(30_000_000_000, false);
        Assert.Equal((600, 1200), (low, high));
        var (lowFirst, highFirst) = Mp4Tools.Estimate(30_000_000_000, true);
        Assert.Equal((900, 1800), (lowFirst, highFirst));

        // The largest file measured (22.5 GB; 118 MB/s cold, about 3.2 minutes a read): a read's limit far above it.
        Assert.Equal((450, 900), Mp4Tools.Estimate(22_500_000_000, false));
        Assert.InRange(Mp4Tools.ReadLimit(22_500_000_000), TimeSpan.FromMinutes(35), TimeSpan.FromMinutes(40));
    }
}
