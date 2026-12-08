using System;
using System.IO;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.TrackNames.Tracks;

/// <summary>
/// A media file as it was seen: its path, size and last-write time (UTC). Two identities are compared with the time to
/// the whole second (<see cref="Compare"/>).
/// </summary>
/// <remarks>
/// <para>Jellyfin stores a size and a last-write time with each item, but not always together (12.4,
/// <c>MetadataService</c>): a refresh that finds the file's time moved by more than a second sets
/// <c>DateModified</c> at once, before the providers run, while <c>Size</c> is set only when the item is saved
/// afterwards. So while the probe saves the streams of a replaced file, <see cref="FromItem"/> gives the new time with
/// the old size. And Jellyfin reads a file again only when its time moved by more than a second.</para>
/// <para>Hence two sources: <see cref="FromItem"/> (no disk access) for the scan, where the item is settled; and
/// <see cref="FromFileSystem"/> (one look at the file's entry, never a read of the file) where the file itself is being
/// read again, such as inside the stream-saving step. Both give the time in UTC; <see cref="Compare"/> ignores what is
/// below a second, since file systems and Jellyfin's store keep different precision.</para>
/// </remarks>
/// <param name="Path">The file's path.</param>
/// <param name="Size">The file's size in bytes, when known.</param>
/// <param name="LastWriteUtc">The file's last-write time (UTC), when known.</param>
internal sealed record FileIdentity(string? Path, long? Size, DateTime? LastWriteUtc)
{
    /// <summary>
    /// Gets a sample of the file's content (<see cref="FileSample"/>: a hash of its first and last 64 KiB), when it was
    /// taken: only for a file whose tracks have names kept in Jellyfin. <see cref="Compare"/> doesn't look at it.
    /// </summary>
    public string? Sample { get; init; }

    /// <summary>
    /// Gets an item's file as Jellyfin stored it: <c>Path</c>, <c>Size</c> and <c>DateModified</c>. See the remarks for
    /// when the size lags behind.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>The identity; a missing size or time is null.</returns>
    public static FileIdentity FromItem(BaseItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var size = item.Size is > 0 ? item.Size : null;
        DateTime? written = item.DateModified == DateTime.MinValue ? null : DateTime.SpecifyKind(item.DateModified, DateTimeKind.Utc);
        return new FileIdentity(string.IsNullOrEmpty(item.Path) ? null : item.Path, size, written);
    }

    /// <summary>
    /// Gets a file's identity from the file system: one look at its directory entry (size and last-write time), never a
    /// read of the file.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The identity, or null when there is no such file or it can't be looked at.</returns>
    public static FileIdentity? FromFileSystem(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileIdentity(path, info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// Compares a recorded identity with the current one, the times to the whole second.
    /// </summary>
    /// <param name="recorded">The identity recorded earlier.</param>
    /// <param name="current">The identity now.</param>
    /// <returns><see cref="FileIdentityMatch.Same"/> when all three agree; <see cref="FileIdentityMatch.Moved"/> when only the
    /// path differs (a move keeps the size and the last-write time); <see cref="FileIdentityMatch.Changed"/> when the size or
    /// the last-write time differs (a new file, or one written to); <see cref="FileIdentityMatch.Unknown"/> when the size or
    /// the time is missing on either side, so nothing can be said.</returns>
    public static FileIdentityMatch Compare(FileIdentity recorded, FileIdentity current)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(current);
        if (recorded.Size is null || current.Size is null || recorded.LastWriteUtc is null || current.LastWriteUtc is null)
        {
            return FileIdentityMatch.Unknown;
        }

        if (recorded.Size != current.Size || WholeSeconds(recorded.LastWriteUtc.Value) != WholeSeconds(current.LastWriteUtc.Value))
        {
            return FileIdentityMatch.Changed;
        }

        return SamePath(recorded.Path, current.Path) ? FileIdentityMatch.Same : FileIdentityMatch.Moved;
    }

    /// <summary>
    /// Gets whether two paths name the same file: on Windows compared ignoring case, with <c>/</c> and <c>\</c> alike;
    /// elsewhere as written (Linux's names differ by case, and a backslash is a character of a name there).
    /// </summary>
    /// <param name="a">One path.</param>
    /// <param name="b">The other.</param>
    /// <returns>Whether they are the same.</returns>
    internal static bool SamePath(string? a, string? b)
        => OperatingSystem.IsWindows()
            ? string.Equals(a?.Replace('/', '\\'), b?.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase)
            : string.Equals(a, b, StringComparison.Ordinal);

    // A time as compared: UTC (a time without a kind is taken as UTC, as Jellyfin stores them), to the whole second.
    private static long WholeSeconds(DateTime time)
    {
        var utc = time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time;
        return utc.Ticks / TimeSpan.TicksPerSecond;
    }
}
