using System.IO;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Files.Mp4;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// A test's look at the MP4 writer's names beside a file, whichever job's they are: each job's copy and backup carry
/// its id (<c>&lt;stem&gt;.tntmp-&lt;job&gt;.mp4</c>, <c>&lt;stem&gt;.mp4.tnbak-&lt;job&gt;</c>).
/// </summary>
internal static class Mp4Names
{
    /// <summary>
    /// Gets the copy beside a file: the one there (a test runs one job at a time), else a name no file has.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The copy's path.</returns>
    public static string Temp(string path) => One(path, ".tntmp-") ?? Mp4Swap.TempOf(path);

    /// <summary>
    /// Gets the backup beside a file: the one there, else a name no file has.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The backup's path.</returns>
    public static string Backup(string path) => One(path, ".tnbak-") ?? Mp4Swap.BackupOf(path);

    /// <summary>
    /// Gets whether nothing of the writer's is beside a file (any job's names, and the names before 0.12.16).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>Whether nothing is.</returns>
    public static bool NoneBeside(string path) => Mp4Swap.LeftoversOf(path).Count == 0;

    private static string? One(string path, string mark)
        => Mp4Swap.LeftoversOf(path).SingleOrDefault(f => Path.GetFileName(f).Contains(mark, System.StringComparison.OrdinalIgnoreCase));
}
