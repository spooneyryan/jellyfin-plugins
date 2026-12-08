using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// The byte backup taken before mkvpropedit writes: everything before the first
/// Cluster (the head), the end of the file (the tail: from the first element the SeekHead lists after the clusters, and
/// at least the last <see cref="MinTail"/>), and the file's length. mkvpropedit changes only those parts, so writing
/// them back and setting the length gives back the file byte for byte, even one a killed write left without its track
/// list (every time, in the kill tests).
/// </summary>
/// <remarks>
/// <para>Two samples of the clusters, the 64 KiB right after the head and the 64 KiB right before the tail, are kept as
/// hashes: a restore checks them first and refuses a file whose clusters aren't the ones backed up (a file replaced
/// since), so a backup is never written into another file.</para>
/// <para>The files: <c>head.bin</c> and <c>tail.bin</c> in the job's folder, flushed to the disk before mkvpropedit
/// starts; what they are and where they go is <see cref="MkvBackupInfo"/>, kept in the job and beside them in
/// <c>backup.json</c>, so a backup is known even when the job's state after it was lost.</para>
/// </remarks>
internal static class MkvBackup
{
    /// <summary>The least of the file's end that is backed up.</summary>
    public const long MinTail = 4L << 20;

    /// <summary>The most a head or a tail may be: a larger one means a layout Track Names doesn't write into.</summary>
    public const long MaxPart = 512L << 20;

    /// <summary>The head's file in the job's folder.</summary>
    public const string HeadFile = "head.bin";

    /// <summary>The tail's file in the job's folder.</summary>
    public const string TailFile = "tail.bin";

    /// <summary>What the backup holds (<see cref="MkvBackupInfo"/>), in the job's folder beside it.</summary>
    public const string InfoFile = "backup.json";

    private const int GuardSize = 64 * 1024;

    /// <summary>
    /// Backs a file up into a folder.
    /// </summary>
    /// <param name="path">The MKV file.</param>
    /// <param name="folder">The job's folder (created).</param>
    /// <returns>What was backed up.</returns>
    /// <exception cref="InvalidDataException">The file's layout can't be read, or a part is larger than
    /// <see cref="MaxPart"/>.</exception>
    /// <exception cref="IOException">The file or the folder can't be read or written.</exception>
    public static MkvBackupInfo Take(string path, string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(folder);
        Directory.CreateDirectory(folder);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
        var layout = MkvLayout.Read(file);
        var length = layout.Length;
        var head = layout.FirstCluster;
        var tailStart = Math.Max(head, Math.Min(length - MinTail, layout.FirstListedAfterClusters ?? long.MaxValue));
        if (head > MaxPart || length - tailStart > MaxPart)
        {
            throw new InvalidDataException("The file's header or end is larger than Track Names backs up before a write.");
        }

        var headHash = Copy(file, 0, head, Path.Combine(folder, HeadFile));
        var tailHash = Copy(file, tailStart, length - tailStart, Path.Combine(folder, TailFile));
        var (guardStart, guardEnd) = Guards(head, tailStart);
        var info = new MkvBackupInfo
        {
            Length = length,
            Head = head,
            TailStart = tailStart,
            HeadSha256 = headHash,
            TailSha256 = tailHash,
            GuardStartSha256 = guardStart is { } a ? Hash(file, a.Offset, a.Count) : null,
            GuardEndSha256 = guardEnd is { } b ? Hash(file, b.Offset, b.Count) : null
        };
        DurableFiles.Write(Path.Combine(folder, InfoFile), JsonSerializer.SerializeToUtf8Bytes(info));
        DurableFiles.FlushFolder(folder);
        return info;
    }

    /// <summary>
    /// Gets whether a file still has the clusters a backup was taken from: the two samples' hashes are the same. A file
    /// whose clusters can't be sampled (shorter than the backup's tail start) doesn't.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="backup">The backup.</param>
    /// <returns>Whether it does.</returns>
    public static bool SameClusters(string path, MkvBackupInfo backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
        if (file.Length < backup.TailStart)
        {
            return false;
        }

        var (guardStart, guardEnd) = Guards(backup.Head, backup.TailStart);
        return Equals(guardStart is { } a ? Hash(file, a.Offset, a.Count) : null, backup.GuardStartSha256)
            && Equals(guardEnd is { } b ? Hash(file, b.Offset, b.Count) : null, backup.GuardEndSha256);
    }

    /// <summary>
    /// Writes a backup back: the length, the head and the tail, each streamed from its file and flushed to the disk,
    /// then reads them back and compares their hashes. Refused (nothing written) when the file isn't there, its clusters
    /// aren't the backup's (<see cref="SameClusters"/>), or the backup's files aren't the ones taken. The file is opened
    /// so that readers (a player, Jellyfin's ffmpeg) may keep it open; only another writer makes the open fail.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="folder">The job's folder, with the backup's files.</param>
    /// <param name="backup">The backup.</param>
    /// <returns>Null when the file is as it was backed up; otherwise why it isn't.</returns>
    /// <exception cref="IOException">The file or the backup couldn't be read or written (the file open for writing
    /// elsewhere, the disk full, ...): the caller tries again later.</exception>
    /// <exception cref="UnauthorizedAccessException">The file can't be written.</exception>
    public static string? Restore(string path, string folder, MkvBackupInfo backup) => Restore(path, folder, backup, null);

    /// <summary>
    /// <see cref="Restore(string, string, MkvBackupInfo)"/>, stopped after some bytes are written, as a process killed
    /// mid-restore would leave the file: for the tests of the recovery.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="folder">The job's folder.</param>
    /// <param name="backup">The backup.</param>
    /// <param name="stopAfter">How many bytes are written before it stops (an <see cref="IOException"/>); null for all.</param>
    /// <returns>Null when the file is as it was backed up; otherwise why it isn't.</returns>
    internal static string? Restore(string path, string folder, MkvBackupInfo backup, long? stopAfter)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (CheckFiles(folder, backup) is { } bad)
        {
            return bad;
        }

        if (!File.Exists(path))
        {
            return "The file isn't there any more (moved or deleted).";
        }

        if (!SameClusters(path, backup))
        {
            return "The file's video and audio data aren't the ones backed up: the file was replaced or changed by something else since.";
        }

        var written = 0L;
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.WriteThrough))
        {
            file.SetLength(backup.Length);
            file.Position = 0;
            written = CopyInto(Path.Combine(folder, HeadFile), file, written, stopAfter);
            file.Position = backup.TailStart;
            CopyInto(Path.Combine(folder, TailFile), file, written, stopAfter);
            file.Flush(true);
        }

        return Matches(path, backup) ? null : "The file didn't read back as it was backed up after the restore.";
    }

    /// <summary>
    /// Gets whether a file is byte for byte as it was backed up: its length, its head and its tail (the clusters between
    /// aren't read). False when it isn't there.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="backup">The backup.</param>
    /// <returns>Whether it is.</returns>
    /// <exception cref="IOException">The file couldn't be read.</exception>
    public static bool Matches(string path, MkvBackupInfo backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (!File.Exists(path))
        {
            return false;
        }

        using var check = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
        return check.Length == backup.Length
            && Equals(Hash(check, 0, backup.Head), backup.HeadSha256)
            && Equals(Hash(check, backup.TailStart, backup.Length - backup.TailStart), backup.TailSha256);
    }

    /// <summary>
    /// Checks a backup's files against what was taken: their lengths and hashes, streamed.
    /// </summary>
    /// <param name="folder">The job's folder.</param>
    /// <param name="backup">The backup.</param>
    /// <returns>Null when they are the ones taken; otherwise why not.</returns>
    public static string? CheckFiles(string folder, MkvBackupInfo backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var head = Path.Combine(folder, HeadFile);
        var tail = Path.Combine(folder, TailFile);
        if (!File.Exists(head) || !File.Exists(tail))
        {
            return "The backup's files aren't there.";
        }

        using var h = new FileStream(head, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
        using var t = new FileStream(tail, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
        return h.Length == backup.Head && t.Length == backup.Length - backup.TailStart
            && Equals(Hash(h, 0, h.Length), backup.HeadSha256) && Equals(Hash(t, 0, t.Length), backup.TailSha256)
            ? null
            : "The backup's files aren't the ones taken before the write.";
    }

    /// <summary>
    /// Gets whether a job's folder holds a backup's files.
    /// </summary>
    /// <param name="folder">The job's folder.</param>
    /// <returns>Whether it does.</returns>
    public static bool HasFiles(string folder) => File.Exists(Path.Combine(folder, HeadFile)) || File.Exists(Path.Combine(folder, TailFile));

    /// <summary>
    /// Reads what a backup holds from its own record in the job's folder (<see cref="InfoFile"/>), written with the backup:
    /// a backup is known even when the job's state wasn't saved after it.
    /// </summary>
    /// <param name="folder">The job's folder.</param>
    /// <returns>The backup, or null when there is none or it can't be read.</returns>
    public static MkvBackupInfo? ReadInfo(string folder)
    {
        try
        {
            var file = Path.Combine(folder, InfoFile);
            return File.Exists(file) ? JsonSerializer.Deserialize<MkvBackupInfo>(File.ReadAllBytes(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes a backup's files (after a write that checked out); never throws.
    /// </summary>
    /// <param name="folder">The job's folder.</param>
    public static void Delete(string folder)
    {
        foreach (var name in new[] { HeadFile, TailFile, InfoFile })
        {
            try
            {
                File.Delete(Path.Combine(folder, name));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left behind: the job's folder is pruned later.
            }
        }
    }

    // The two cluster samples: right after the head and right before the tail, within the clusters.
    private static ((long Offset, int Count)? Start, (long Offset, int Count)? End) Guards(long head, long tailStart)
    {
        var span = tailStart - head;
        if (span <= 0)
        {
            return (null, null);
        }

        var count = (int)Math.Min(GuardSize, span);
        return ((head, count), (tailStart - count, count));
    }

    private static string Copy(FileStream source, long offset, long count, string target)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
        {
            source.Position = offset;
            var buffer = new byte[1 << 20];
            var left = count;
            while (left > 0)
            {
                var read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                if (read == 0)
                {
                    throw new IOException("The file ended early while it was backed up.");
                }

                hash.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
                left -= read;
            }

            output.Flush(true);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string Hash(FileStream source, long offset, long count)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        source.Position = offset;
        var buffer = new byte[1 << 20];
        var left = count;
        while (left > 0)
        {
            var read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
            if (read == 0)
            {
                throw new IOException("The file ended early.");
            }

            hash.AppendData(buffer, 0, read);
            left -= read;
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // Streams a backup's part into the file at its position; stops (as a kill would) once the bytes written reach stopAfter.
    private static long CopyInto(string part, FileStream target, long written, long? stopAfter)
    {
        using var source = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (stopAfter is { } stop && written + read >= stop)
            {
                target.Write(buffer, 0, (int)Math.Max(0, stop - written));
                target.Flush(true);
                throw new IOException("The restore was stopped (a test's stand-in for a kill).");
            }

            target.Write(buffer, 0, read);
            written += read;
        }

        return written;
    }

    private static bool Equals(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);
}
