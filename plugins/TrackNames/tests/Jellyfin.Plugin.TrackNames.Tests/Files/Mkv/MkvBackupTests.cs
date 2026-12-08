using System;
using System.IO;
using System.Security.Cryptography;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Tests.Jobs;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files.Mkv;

/// <summary>
/// The byte backup: the layout read to the first Cluster, the head and the tail backed up, put back
/// byte for byte, and never written into a file whose clusters are other ones.
/// </summary>
public sealed class MkvBackupTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void TheLayout_FindsTheFirstCluster_AndTheCuesTheSeekHeadListsAfterIt()
    {
        var path = _temp.Combine("a.mkv");
        var (cluster, cues) = SyntheticMkv.Write(path);

        using var file = File.OpenRead(path);
        var layout = MkvLayout.Read(file);

        Assert.Equal((file.Length, cluster, (long?)cues), (layout.Length, layout.FirstCluster, layout.FirstListedAfterClusters));
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0, 0 })]
    [InlineData(new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x84, 0x42, 0x86, 0x81, 0x01 })]
    public void AFileThatIsntMatroska_OrHasNoCluster_IsRefused(byte[] bytes)
    {
        var path = _temp.Combine("bad.mkv");
        File.WriteAllBytes(path, bytes);

        Assert.Throws<InvalidDataException>(() => MkvBackup.Take(path, _temp.Combine("job")));
    }

    [Fact]
    public void ABackup_PutsAChangedHeadAndEnd_AndLength_BackByteForByte()
    {
        var path = _temp.Combine("a.mkv");
        var (cluster, _) = SyntheticMkv.Write(path);
        var original = Sha(path);
        var folder = _temp.Combine("job");

        var backup = MkvBackup.Take(path, folder);
        Assert.Equal(cluster, backup.Head);
        Assert.True(backup.Length - backup.TailStart >= MkvBackup.MinTail);

        // As a write cut off half way leaves a file: the track headers half written, and more at the end.
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            file.Position = 60;
            file.Write(new byte[500]);
            file.Position = file.Length;
            file.Write(new byte[4096]);
        }

        Assert.NotEqual(original, Sha(path));
        Assert.True(MkvBackup.SameClusters(path, backup));
        Assert.Null(MkvBackup.Restore(path, folder, backup));
        Assert.Equal(original, Sha(path));

        MkvBackup.Delete(folder);
        Assert.False(File.Exists(Path.Combine(folder, MkvBackup.HeadFile)));
    }

    [Fact]
    public void ARestore_IsRefused_ForAFileWithOtherClusters_OrABackupThatChanged()
    {
        var path = _temp.Combine("a.mkv");
        SyntheticMkv.Write(path);
        var folder = _temp.Combine("job");
        var backup = MkvBackup.Take(path, folder);

        // Another file in its place (a remux, say): same layout, other clusters.
        SyntheticMkv.Write(path, seed: 99);
        var replaced = Sha(path);
        Assert.False(MkvBackup.SameClusters(path, backup));
        Assert.Contains("replaced or changed", MkvBackup.Restore(path, folder, backup), StringComparison.Ordinal);
        Assert.Equal(replaced, Sha(path));

        SyntheticMkv.Write(path);
        File.AppendAllText(Path.Combine(folder, MkvBackup.HeadFile), "x");
        Assert.Contains("aren't the ones taken", MkvBackup.Restore(path, folder, backup), StringComparison.Ordinal);
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
