using System;
using System.ComponentModel;
using System.IO;

namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// Saves of the plugin's own files that are on the disk when they return, as a file job's state must be before
/// mkvpropedit starts: the bytes written through and flushed to a temporary file, the temporary file moved over the old
/// one with the move itself flushed (Windows' <c>MOVEFILE_WRITE_THROUGH</c>; on Linux the folder is flushed after the
/// rename with <c>fsync</c>), so a power cut leaves the old file or the new one, never a lost one.
/// </summary>
internal static class DurableFiles
{
    private const uint MoveReplaceExisting = 1;
    private const uint MoveWriteThrough = 8;

    /// <summary>
    /// Writes a file durably: a temporary file beside it, flushed, then moved over it, the move flushed.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="bytes">Its content.</param>
    /// <exception cref="IOException">It couldn't be written.</exception>
    public static void Write(string path, ReadOnlySpan<byte> bytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
        {
            stream.Write(bytes);
            stream.Flush(true);
        }

        Replace(temporary, path);
    }

    /// <summary>
    /// Moves a file over another, returning once the move is on the disk.
    /// </summary>
    /// <param name="source">The file.</param>
    /// <param name="target">Where it goes (replaced).</param>
    /// <exception cref="IOException">It couldn't be moved.</exception>
    public static void Replace(string source, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!NativeMethods.MoveFileEx(source, target, MoveReplaceExisting | MoveWriteThrough))
            {
                throw new IOException("Track Names couldn't move " + source + " to " + target + ": " + new Win32Exception().Message);
            }

            return;
        }

        File.Move(source, target, overwrite: true);
        FlushFolder(Path.GetDirectoryName(target));
    }

    /// <summary>
    /// Flushes a folder's entries to the disk on Linux (a file created or renamed in it), as far as the system lets it;
    /// nothing on Windows, where the moves are written through. Never throws.
    /// </summary>
    /// <param name="folder">The folder.</param>
    public static void FlushFolder(string? folder)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(folder))
        {
            return;
        }

        try
        {
            var descriptor = NativeMethods.Open(folder, 0);
            if (descriptor < 0)
            {
                return;
            }

            _ = NativeMethods.Fsync(descriptor);
            _ = NativeMethods.Close(descriptor);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not a libc this can call: the rename stands, only less surely flushed.
        }
    }
}
