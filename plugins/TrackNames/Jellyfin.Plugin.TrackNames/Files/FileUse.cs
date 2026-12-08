using System;
using System.Buffers.Binary;
using System.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// The two looks at a file itself, beyond its attributes: its count of hard links, and whether it can be opened alone
/// (nobody else has it open). Neither reads a byte of it. They are used only in the file check, and later right
/// before a write.
/// </summary>
internal static class FileUse
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    /// <summary>
    /// Gets how many hard links a file has: names of the same data (a torrent client's seeding copy, say), all of
    /// which a write would change. Opened shared, never in anyone's way: Windows' <c>GetFileInformationByHandle</c>;
    /// Linux's <c>statx</c>.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="logger">Where a failure is logged (debug).</param>
    /// <returns>The count; null when it can't be told (another system, the file can't be opened).</returns>
    public static int? LinkCount(string path, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return NativeMethods.GetFileInformationByHandle(handle, out var information) ? (int)information.NumberOfLinks : null;
            }

            if (OperatingSystem.IsLinux())
            {
                var buffer = new byte[256];
                return NativeMethods.Statx(-100, path, 0, 4, buffer) == 0 && (BinaryPrimitives.ReadUInt32LittleEndian(buffer) & 4) != 0
                    ? (int)BitConverter.ToUInt32(buffer, 16)
                    : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            logger.LogDebug(ex, "Track Names couldn't count a file's hard links");
        }

        return null;
    }

    /// <summary>
    /// Opens a file alone (sharing nothing) and closes it at once, reading nothing: it fails while another program has
    /// it open, ffmpeg transcoding it or extracting its trickplay images, chapter images, subtitles or keyframes, for
    /// one. For that instant nobody else can open the file, so it is kept as short as it can be. On Windows every open
    /// counts; on Linux the lock is advisory, so only programs that lock the file are seen (ffmpeg isn't), and the
    /// sessions are the check there.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>Null when it could be opened alone; otherwise why not, for the user.</returns>
    public static string? OpenAlone(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None).Dispose();
            return null;
        }
        catch (IOException ex) when (ex.HResult is SharingViolation or LockViolation)
        {
            return "Another program has the file open (Jellyfin may be converting it, or reading its images, subtitles or keyframes); try again when it's done.";
        }
        catch (IOException ex)
        {
            return "The file couldn't be opened alone: " + ex.Message;
        }
        catch (UnauthorizedAccessException)
        {
            return "Jellyfin's account may not open the file.";
        }
    }
}
