using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// The MP4 writer's swap of the checked copy and the original, and its recovery: three names in the file's folder, the
/// file's own (the item's path), the job's copy <c>&lt;stem&gt;.tntmp-&lt;job&gt;.mp4</c> (<c>.m4v</c> for an M4V)
/// and the job's backup <c>&lt;stem&gt;.mp4.tnbak-&lt;job&gt;</c> (the original while the copy is checked under its
/// name), where <c>&lt;job&gt;</c> is the first 8 hex digits of the job's id: no two jobs, and no two files of one
/// stem, share a name. Jobs saved before 0.12.16 have <c>&lt;stem&gt;.tntmp.mp4</c> and <c>&lt;stem&gt;.tnbak</c>. Each step is one rename or one
/// delete, worked out from what the three names hold right before it (<see cref="Look"/>, by each file's fingerprint),
/// so the same loop swaps, puts back and finishes a swap a stop interrupted, from whichever state it left.
/// </summary>
/// <remarks>
/// <para>The rules (<see cref="Next"/>): nothing is deleted unless the original or the copy is safe under the file's
/// name (a copy that didn't check out after the swap is replaced by the original in one rename); a file that is
/// neither the original nor the copy is never touched; a missing name gets the file that is wanted back under it first.
/// Wanting the original puts it back; wanting the copy swaps it in; <c>tidy</c> also removes the other names once the
/// wanted file is under the name.</para>
/// </remarks>
internal sealed partial class Mp4Swap
{
    /// <summary>The copy's mark, before its extension.</summary>
    public const string TempMark = ".tntmp";

    /// <summary>The backup's extension.</summary>
    public const string BackupExtension = ".tnbak";

    /// <summary>How many times a rename or a delete is tried (a player or a virus scanner holding the file).</summary>
    public const int Tries = 3;

    /// <summary>The most steps one run takes: more means the files keep changing under it.</summary>
    private const int MaxSteps = 12;

    private readonly long? _originalSize;
    private readonly long? _copySize;

    /// <summary>
    /// Initializes a new instance of the <see cref="Mp4Swap"/> class.
    /// </summary>
    /// <param name="path">The file (the item's path).</param>
    /// <param name="originalFingerprint">The original's fingerprint.</param>
    /// <param name="copyFingerprint">The checked copy's fingerprint; null before there is one.</param>
    /// <param name="originalSize">The original's size, to skip reading files of another size.</param>
    /// <param name="copySize">The copy's size.</param>
    /// <param name="tempPath">The copy's name; by default the name before 0.12.16 (<see cref="TempOf(string)"/>).</param>
    /// <param name="backupPath">The backup's name; by default the name before 0.12.16.</param>
    public Mp4Swap(string path, string originalFingerprint, string? copyFingerprint, long? originalSize = null, long? copySize = null, string? tempPath = null, string? backupPath = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(originalFingerprint);
        Path = path;
        TempPath = string.IsNullOrEmpty(tempPath) ? TempOf(path) : tempPath;
        BackupPath = string.IsNullOrEmpty(backupPath) ? BackupOf(path) : backupPath;
        OriginalFingerprint = originalFingerprint;
        CopyFingerprint = copyFingerprint;
        _originalSize = originalSize;
        _copySize = copySize;
    }

    /// <summary>Gets the file's own name.</summary>
    public string Path { get; }

    /// <summary>Gets the copy's name.</summary>
    public string TempPath { get; }

    /// <summary>Gets the backup's name.</summary>
    public string BackupPath { get; }

    /// <summary>Gets the original's fingerprint.</summary>
    public string OriginalFingerprint { get; }

    /// <summary>Gets the copy's fingerprint.</summary>
    public string? CopyFingerprint { get; }

    /// <summary>Gets or sets the attributes a file put under the name from the copy takes (<see cref="Mp4Attributes"/>).</summary>
    public Mp4Attributes? Attributes { get; set; }

    /// <summary>Gets or sets how long a failed step waits before it is tried again.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets a hook run before each step (the tests stop a swap there).</summary>
    internal Action<Mp4Step, Mp4Scene>? BeforeStep { get; set; }

    /// <summary>Gets or sets the file operations (the tests make one fail).</summary>
    internal Action<Mp4Step, Mp4Swap>? Operation { get; set; }

    /// <summary>
    /// Gets a job's copy's name for a file: <c>&lt;stem&gt;.tntmp-&lt;job&gt;&lt;extension&gt;</c> in its folder.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="job">The job.</param>
    /// <returns>The copy's path.</returns>
    public static string TempOf(string path, Guid job)
        => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? string.Empty, System.IO.Path.GetFileNameWithoutExtension(path) + TempMark + "-" + Short(job) + System.IO.Path.GetExtension(path));

    /// <summary>
    /// Gets a job's backup's name for a file: <c>&lt;file name&gt;.tnbak-&lt;job&gt;</c> in its folder.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="job">The job.</param>
    /// <returns>The backup's path.</returns>
    public static string BackupOf(string path, Guid job)
        => path + BackupExtension + "-" + Short(job);

    /// <summary>
    /// Gets the copy's name before 0.12.16, the same for every job: <c>&lt;stem&gt;.tntmp&lt;extension&gt;</c>.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The copy's path.</returns>
    public static string TempOf(string path)
        => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? string.Empty, System.IO.Path.GetFileNameWithoutExtension(path) + TempMark + System.IO.Path.GetExtension(path));

    /// <summary>
    /// Gets the backup's name before 0.12.16, the same for every job and for files of one stem:
    /// <c>&lt;stem&gt;.tnbak</c>.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The backup's path.</returns>
    public static string BackupOf(string path)
        => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? string.Empty, System.IO.Path.GetFileNameWithoutExtension(path) + BackupExtension);

    /// <summary>
    /// Gets whether a file name is one of the swap's own (<c>….tntmp-&lt;job&gt;.mp4</c>, <c>….tnbak-&lt;job&gt;</c>, and
    /// the names before 0.12.16, <c>….tntmp.mp4</c>, <c>….tntmp.m4v</c> and <c>….tnbak</c>), which Jellyfin's library
    /// must never take for a video (<see cref="TrackNamesIgnoreRule"/>).
    /// </summary>
    /// <param name="name">The file's name or path.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsOwnName(string? name)
    {
        var file = System.IO.Path.GetFileName(name ?? string.Empty);
        return file.EndsWith(BackupExtension, StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(TempMark + ".mp4", StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(TempMark + ".m4v", StringComparison.OrdinalIgnoreCase)
            || OwnName().IsMatch(file);
    }

    /// <summary>
    /// Gets the files beside a file that have a name the swap gives its copy or backup (any job's, and the names before
    /// 0.12.16): a write is refused while one is there, since it is an earlier write's or another program's.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>Their paths; none when the folder can't be read.</returns>
    public static IReadOnlyList<string> LeftoversOf(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var folder = System.IO.Path.GetDirectoryName(path) ?? string.Empty;
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        var name = System.IO.Path.GetFileName(path);
        var extension = System.IO.Path.GetExtension(path);
        var legacy = new[] { System.IO.Path.GetFileName(TempOf(path)), System.IO.Path.GetFileName(BackupOf(path)) };
        try
        {
            return Directory.EnumerateFileSystemEntries(folder)
                .Where(entry =>
                {
                    var file = System.IO.Path.GetFileName(entry);
                    return legacy.Contains(file, StringComparer.OrdinalIgnoreCase)
                        || (file.StartsWith(stem + TempMark + "-", StringComparison.OrdinalIgnoreCase) && file.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && OwnName().IsMatch(file))
                        || (file.StartsWith(name + BackupExtension + "-", StringComparison.OrdinalIgnoreCase) && OwnName().IsMatch(file));
                })
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // A job's mark in its files' names: the first 8 hex digits of its id.
    private static string Short(Guid job) => job.ToString("N", System.Globalization.CultureInfo.InvariantCulture)[..8];

    [GeneratedRegex(@"\.tntmp-[0-9a-f]{8}\.(mp4|m4v)$|\.tnbak-[0-9a-f]{8}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnName();

    /// <summary>
    /// Works out the next step (see the class's remarks).
    /// </summary>
    /// <param name="scene">What the names hold now.</param>
    /// <param name="want">The file wanted under the name: <see cref="Mp4FileState.Original"/> or
    /// <see cref="Mp4FileState.Copy"/>.</param>
    /// <param name="tidy">Whether the other names are removed once the wanted file is under the name.</param>
    /// <returns>The step; or, when there is none, how it ends (the state under the name), or why it is stuck.</returns>
    public static (Mp4Step? Step, Mp4FileState? Ending, string? Stuck) Next(Mp4Scene scene, Mp4FileState want, bool tidy)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var (name, backup, temp) = (scene.Name, scene.Backup, scene.Temp);
        static bool Ours(Mp4FileState state) => state is Mp4FileState.Original or Mp4FileState.Copy;

        // The wanted file is under the name: done, once the other names are gone (when tidying).
        if (name == want)
        {
            return tidy && Ours(backup) ? (Mp4Step.DeleteBackup, null, null)
                : tidy && Ours(temp) ? (Mp4Step.DeleteTemp, null, null)
                : (null, name, null);
        }

        switch (name)
        {
            case Mp4FileState.Original:
                // The copy is wanted: swapped in from .tntmp, with .tnbak free for the original (a second name of the
                // original there, from a Linux swap a stop cut short, goes first).
                if (temp != Mp4FileState.Copy)
                {
                    return (null, null, "the checked copy isn't there to swap in (" + scene + ")");
                }

                return backup switch
                {
                    Mp4FileState.Missing => (Mp4Step.Swap, null, null),
                    Mp4FileState.Original or Mp4FileState.Copy => (Mp4Step.DeleteBackup, null, null),
                    _ => (null, null, "another file has the backup's name (" + scene + "); it is left as it is")
                };
            case Mp4FileState.Copy:
                // The original is wanted back: renamed from .tnbak over the copy (the name never empty); the copy under
                // the name goes only while the original is safe elsewhere; without it, the copy stays.
                if (backup == Mp4FileState.Original)
                {
                    return (Mp4Step.BackupOverName, null, null);
                }

                if (temp == Mp4FileState.Original)
                {
                    return (Mp4Step.DeleteName, null, null);
                }

                return tidy && backup == Mp4FileState.Copy ? (Mp4Step.DeleteBackup, null, null)
                    : tidy && temp == Mp4FileState.Copy ? (Mp4Step.DeleteTemp, null, null)
                    : (null, Mp4FileState.Copy, null);
            case Mp4FileState.Missing:
                // The name gets the wanted file back, else whichever of ours there is.
                return backup == want ? (Mp4Step.BackupToName, null, null)
                    : temp == want ? (Mp4Step.TempToName, null, null)
                    : Ours(backup) ? (Mp4Step.BackupToName, null, null)
                    : Ours(temp) ? (Mp4Step.TempToName, null, null)
                    : (null, null, "neither the original nor the copy is there (" + scene + ")");
            default:
                // Another file under the name: nothing of ours is touched.
                return Ours(backup) || Ours(temp)
                    ? (null, null, "the file under its name is neither the original nor the copy (" + scene + "); nothing was moved")
                    : (null, Mp4FileState.Other, null);
        }
    }

    /// <summary>
    /// Tells what a name holds, by its fingerprint.
    /// </summary>
    /// <param name="path">The name.</param>
    /// <returns>What it holds; <see cref="Mp4FileState.Other"/> for a file that can't be read.</returns>
    public Mp4FileState Identify(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                return Mp4FileState.Other;
            }

            if (!File.Exists(path))
            {
                return Mp4FileState.Missing;
            }

            var length = new FileInfo(path).Length;
            var original = _originalSize is null || _originalSize == length;
            var copy = CopyFingerprint is not null && (_copySize is null || _copySize == length);
            if (!original && !copy)
            {
                return Mp4FileState.Other;
            }

            var fingerprint = Mp4Layout.Fingerprint(path);
            return fingerprint is null ? Mp4FileState.Other
                : string.Equals(fingerprint, OriginalFingerprint, StringComparison.Ordinal) ? Mp4FileState.Original
                : string.Equals(fingerprint, CopyFingerprint, StringComparison.Ordinal) ? Mp4FileState.Copy
                : Mp4FileState.Other;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Mp4FileState.Other;
        }
    }

    /// <summary>
    /// Looks at the three names.
    /// </summary>
    /// <returns>What they hold.</returns>
    public Mp4Scene Look() => new(Identify(Path), Identify(BackupPath), Identify(TempPath));

    /// <summary>
    /// Runs the steps until the wanted file (or the only one left) is under the name, or nothing more can be done;
    /// each step is tried <see cref="Tries"/> times, <see cref="RetryDelay"/> apart.
    /// </summary>
    /// <param name="want">The file wanted under the name.</param>
    /// <param name="tidy">Whether the other names are removed then.</param>
    /// <param name="cancellationToken">Stops waiting between tries (the files stay as the last step left them).</param>
    /// <returns>How it ended.</returns>
    public async Task<Mp4SwapResult> RunAsync(Mp4FileState want, bool tidy, CancellationToken cancellationToken)
    {
        var steps = new List<Mp4Step>();
        var notKept = new List<string>();
        for (var i = 0; i < MaxSteps; i++)
        {
            var scene = Look();
            var (step, ending, stuck) = Next(scene, want, tidy);
            if (step is not { } next)
            {
                return new Mp4SwapResult(ending, scene, stuck, steps, notKept);
            }

            BeforeStep?.Invoke(next, scene);
            string? failed = null;
            var replan = false;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    Do(next, notKept);
                    failed = null;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed = Describe(next) + " failed: " + ex.Message;
                }

                // A step that failed part way (ReplaceFile's error 1177: the original renamed to .tnbak, the copy not
                // moved to the name) left the names otherwise: the next step is worked out from them, never the same
                // step tried again on names it wasn't planned for.
                if (Look() != scene)
                {
                    replan = true;
                    break;
                }

                if (attempt >= Tries)
                {
                    break;
                }

                await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
            }

            if (replan)
            {
                steps.Add(next);
                continue;
            }

            if (failed is not null)
            {
                return new Mp4SwapResult(null, Look(), failed, steps, notKept);
            }

            steps.Add(next);
        }

        return new Mp4SwapResult(null, Look(), "the files kept changing while they were put right", steps, notKept);
    }

    /// <summary>
    /// Gets a step in words, for the log and the job's message.
    /// </summary>
    /// <param name="step">The step.</param>
    /// <returns>The words.</returns>
    public static string Describe(Mp4Step step) => step switch
    {
        Mp4Step.Swap => "swapping the copy in",
        Mp4Step.TempToName => "renaming the copy to the file's name",
        Mp4Step.BackupToName => "renaming the original back to the file's name",
        Mp4Step.BackupOverName => "renaming the original back over the copy under the file's name",
        Mp4Step.DeleteName => "deleting the copy under the file's name",
        Mp4Step.DeleteTemp => "deleting the .tntmp file",
        _ => "deleting the .tnbak file"
    };

    // One step's file operation; a file put under the name is flushed, so a power cut can't undo the rename silently.
    private void Do(Mp4Step step, List<string> notKept)
    {
        if (Operation is { } operation)
        {
            operation(step, this);
            return;
        }

        switch (step)
        {
            case Mp4Step.Swap:
                if (Attributes is { } attributes && notKept.Count == 0)
                {
                    notKept.AddRange(attributes.ApplyTo(TempPath));
                }

                SwapIn();
                Attributes?.ApplyTo(Path);
                Flush(Path);
                break;
            case Mp4Step.TempToName:
                Attributes?.ApplyTo(TempPath);
                File.Move(TempPath, Path, overwrite: false);
                Attributes?.ApplyTo(Path);
                Flush(Path);
                break;
            case Mp4Step.BackupToName:
                File.Move(BackupPath, Path, overwrite: false);
                Flush(Path);
                break;
            case Mp4Step.BackupOverName:
                File.Move(BackupPath, Path, overwrite: true);
                Flush(Path);
                break;
            case Mp4Step.DeleteName:
                File.Delete(Path);
                DurableFiles.FlushFolder(System.IO.Path.GetDirectoryName(Path));
                break;
            case Mp4Step.DeleteTemp:
                File.Delete(TempPath);
                break;
            case Mp4Step.DeleteBackup:
                File.Delete(BackupPath);
                break;
        }
    }

    // The swap itself. Windows: ReplaceFile (the original becomes .tnbak, the copy takes the name, with the original's
    // creation time, access rules and alternate streams). Elsewhere: a second link of the original as .tnbak, then the
    // copy renamed over the name (one atomic rename: the name never goes missing); where links can't be made, the
    // original renamed to .tnbak, then the copy to the name.
    private void SwapIn()
    {
        if (OperatingSystem.IsWindows())
        {
            File.Replace(TempPath, Path, BackupPath, ignoreMetadataErrors: true);
            return;
        }

        var linked = false;
        try
        {
            linked = OperatingSystem.IsLinux() && NativeMethods.Link(Path, BackupPath) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            linked = false;
        }

        if (!linked)
        {
            File.Move(Path, BackupPath, overwrite: false);
        }

        File.Move(TempPath, Path, overwrite: linked);
    }

    // Puts a rename on the disk: Linux flushes the folder; Windows flushes the file's handle, which commits NTFS's log
    // with the rename in it. Best effort.
    private static void Flush(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            DurableFiles.FlushFolder(System.IO.Path.GetDirectoryName(path));
            return;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The rename stands; only less surely on the disk yet.
        }
    }
}
