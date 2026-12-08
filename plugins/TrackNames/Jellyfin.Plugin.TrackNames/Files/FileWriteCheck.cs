using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// What writing a name into an item's file (Part 2) could do now, for the rename dialog: the container, MKVToolNix
/// for an MKV file, the size and free space for an MP4, and every reason a write is ruled out now. Read only: it looks at
/// the file's attributes and its folders', and opens the file without reading it (<see cref="FileUse"/>); the writers
/// check everything again when they run.
/// </summary>
/// <remarks>
/// <para>The order is the writers': the file's kind (a shortcut, a disc, another container), then the path's form, told
/// without the disk (a device path, a share, a mapped network drive or a Linux network mount, a path not in its normal
/// form); then the library folder, which must be there before anything below it is looked at (an unmounted drive must
/// never look like files gone); then links from it down to the file, the file itself, whether it is read-only, whether
/// it has other hard links, and whether it can be opened alone. Playback comes from Jellyfin's sessions.</para>
/// <para>Jellyfin 12.4's transcode manager lists no jobs (it finds one by its play session or output path only), so a
/// transcode is seen through the sessions (<see cref="PlaybackUse"/>: a session transcoding without a playing item
/// counts too, since ffmpeg starts before the client reports playback), and through the open file: ffmpeg's
/// transcodes and its trickplay, chapter-image, subtitle and keyframe extraction keep the file open.</para>
/// </remarks>
internal sealed class FileWriteCheck
{
    private readonly MkvToolNixLocator _mkvToolNix;
    private readonly Func<ILibraryManager?> _library;
    private readonly Func<ISessionManager?> _sessions;
    private readonly ILogger _logger;
    private readonly Func<string, DriveType> _driveType;
    private readonly Func<string, long?> _freeSpace;
    private readonly TimeProvider _time;
    private int _failureLogged;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileWriteCheck"/> class.
    /// </summary>
    /// <param name="mkvToolNix">Finds MKVToolNix.</param>
    /// <param name="library">Gets Jellyfin's library (its folders).</param>
    /// <param name="sessions">Gets Jellyfin's session manager.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="driveType">Gets a drive's type from its root on Windows, a mount's from the file's path on Linux; by
    /// default the system says (<see cref="Mounts.DriveTypeOf"/>).</param>
    /// <param name="freeSpace">Gets the free bytes of a folder's volume; by default the system says.</param>
    /// <param name="time">The clock, for how recently a session was active; by default the system's.</param>
    public FileWriteCheck(
        MkvToolNixLocator mkvToolNix,
        Func<ILibraryManager?> library,
        Func<ISessionManager?> sessions,
        ILogger logger,
        Func<string, DriveType>? driveType = null,
        Func<string, long?>? freeSpace = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(mkvToolNix);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(logger);
        _mkvToolNix = mkvToolNix;
        _library = library;
        _sessions = sessions;
        _logger = logger;
        _driveType = driveType ?? Mounts.DriveTypeOf;
        _freeSpace = freeSpace ?? FreeSpaceOf;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Checks what writing a name into a video's file could do now, for the tracks' answer: never throws but for a
    /// cancel. An unexpected failure gives <see cref="FileRefusals.CheckFailed"/> and is logged (a warning the first time,
    /// then debug), so the tracks are still answered.
    /// </summary>
    /// <param name="video">The item (one version).</param>
    /// <param name="cancellationToken">Stops waiting for MKVToolNix's version.</param>
    /// <returns>What was found.</returns>
    public async Task<TrackNamesFileWriteDto> CheckSafelyAsync(Video video, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(video);
        try
        {
            return await CheckAsync(video, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (Interlocked.Exchange(ref _failureLogged, 1) == 0)
            {
                _logger.LogWarning(ex, "Track Names couldn't check what writing a name into a file could do (item {ItemId}); the tracks are answered without it", video.Id.ToString("N", CultureInfo.InvariantCulture));
            }
            else
            {
                _logger.LogDebug(ex, "Track Names couldn't check what writing a name into a file could do (item {ItemId})", video.Id.ToString("N", CultureInfo.InvariantCulture));
            }

            return new TrackNamesFileWriteDto
            {
                Container = FileContainers.Classify(video.Path, video.Container),
                Refusals = [Refuse(FileRefusals.CheckFailed, "The file couldn't be checked; Jellyfin's log says why. Names can be kept in Jellyfin.")]
            };
        }
    }

    /// <summary>
    /// Checks what writing a name into a video's file could do now.
    /// </summary>
    /// <param name="video">The item (one version).</param>
    /// <param name="cancellationToken">Stops waiting for MKVToolNix's version.</param>
    /// <param name="space">Whether the free space is checked (an MP4 file's room for its copy). The MP4 writer's check
    /// after the copy leaves it out: the copy itself takes that room by then.</param>
    /// <returns>What was found.</returns>
    public async Task<TrackNamesFileWriteDto> CheckAsync(Video video, CancellationToken cancellationToken, bool space = true)
    {
        ArgumentNullException.ThrowIfNull(video);
        var path = video.Path;
        var refusals = new List<TrackNamesFileRefusalDto>();
        var result = new TrackNamesFileWriteDto { Container = FileContainers.Classify(path, video.Container), Refusals = refusals };

        if (video.IsShortcut || string.Equals(Path.GetExtension(path), ".strm", StringComparison.OrdinalIgnoreCase))
        {
            refusals.Add(Refuse(FileRefusals.Shortcut, "A .strm file or another shortcut has no file of its own to write into."));
            return result;
        }

        if (video.VideoType != VideoType.VideoFile)
        {
            refusals.Add(Refuse(FileRefusals.DiscFolder, "A Blu-ray or DVD folder or a disc image isn't one file; names can be kept in Jellyfin only."));
            return result;
        }

        if (result.Container == FileContainers.Other)
        {
            refusals.Add(Refuse(FileRefusals.UnsupportedContainer, FileContainers.WhyNot(path, video.Container)));
            return result;
        }

        var reachable = CheckPath(path!, refusals);
        Playback(video.Id, refusals);

        if (result.Container == FileContainers.Mkv)
        {
            var found = await _mkvToolNix.FindAsync(cancellationToken).ConfigureAwait(false);
            result.MkvToolNix = new TrackNamesMkvToolNixDto
            {
                Found = found.Found,
                Folder = found.Folder,
                FoundIn = found.FoundIn,
                Version = found.Version,
                Problem = found.Problem,
                Checking = found.Checking
            };
            if (found.Checking)
            {
                refusals.Add(Refuse(FileRefusals.Checking, found.Problem ?? "MKVToolNix's version is being checked; look again in a moment."));
            }
            else if (!found.Found)
            {
                refusals.Add(Refuse(FileRefusals.NoMkvToolNix, found.Problem ?? "Install MKVToolNix or set its folder in Settings."));
            }
        }
        else if (reachable && space)
        {
            Space(path!, result, refusals);
        }

        result.Available = refusals.Count == 0;
        return result;
    }

    private static TrackNamesFileRefusalDto Refuse(string code, string text) => new() { Code = code, Text = text };

    private static long? FreeSpaceOf(string folder)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var directory = folder.EndsWith('\\') ? folder : folder + "\\";
                return NativeMethods.GetDiskFreeSpaceEx(directory, out var available, out _, out _) ? (long)Math.Min(available, long.MaxValue) : null;
            }

            return new DriveInfo(folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The path's form, the library folder, links, the file and its read-only flag; returns whether the file is there to
    // look at further.
    private bool CheckPath(string path, List<TrackNamesFileRefusalDto> refusals)
    {
        switch (WritePaths.CheckForm(path, _driveType))
        {
            case FileRefusals.DevicePath:
                refusals.Add(Refuse(FileRefusals.DevicePath, "The file's path is a device path; names can be written only into files on a local drive."));
                return false;
            case FileRefusals.NetworkPath:
                refusals.Add(Refuse(
                    FileRefusals.NetworkPath,
                    OperatingSystem.IsLinux()
                        ? "The file is on a network share or mount (NFS, SMB and the like), or Linux's list of mounts couldn't be read to tell; names can be written only into files on a local drive."
                        : "The file is on a network share or drive; names can be written only into files on a local drive."));
                return false;
            case FileRefusals.NotFullPath:
                refusals.Add(Refuse(FileRefusals.NotFullPath, "The file's path isn't a full local path."));
                return false;
        }

        var locations = (_library()?.GetVirtualFolders() ?? []).SelectMany(f => f.Locations ?? []);
        var location = WritePaths.LocationOf(path, locations);
        if (location is null)
        {
            refusals.Add(Refuse(FileRefusals.NotInLibraryFolder, "The file isn't in any library's folder."));
            return false;
        }

        if (!Directory.Exists(location))
        {
            refusals.Add(Refuse(FileRefusals.LibraryFolderMissing, "The library folder " + location + " isn't there (is its drive connected?). Nothing would be changed."));
            return false;
        }

        if (WritePaths.FindLink(location, path) is { } link)
        {
            refusals.Add(Refuse(
                FileRefusals.Link,
                string.Equals(link.TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
                    ? "The file is a link (a symbolic link or the like), or can't be looked at."
                    : "A folder on the way to the file is a link (a junction or symbolic link), or can't be looked at: " + link));
            return false;
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            refusals.Add(Refuse(FileRefusals.FileMissing, "The file isn't there."));
            _logger.LogDebug(ex, "Track Names couldn't look at a file for the rename dialog");
            return false;
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            refusals.Add(Refuse(FileRefusals.DiscFolder, "The path is a folder, not one file."));
            return false;
        }

        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            refusals.Add(Refuse(FileRefusals.ReadOnly, "The file is read-only."));
        }

        if (FileUse.LinkCount(path, _logger) is > 1 and var links)
        {
            refusals.Add(Refuse(
                FileRefusals.HardLinked,
                string.Create(CultureInfo.InvariantCulture, $"The file has {links} hard links: the same file is also under another name (a torrent client's seeding copy, say), and writing a name into it would change that copy too. Names can be kept in Jellyfin.")));
        }

        if (FileUse.OpenAlone(path) is { } busy)
        {
            refusals.Add(Refuse(FileRefusals.InUse, busy));
        }

        return true;
    }

    private void Playback(Guid itemId, List<TrackNamesFileRefusalDto> refusals)
    {
        IEnumerable<SessionInfo>? sessions;
        try
        {
            sessions = _sessions()?.Sessions?.ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "Track Names couldn't read the playback sessions for the rename dialog");
            return;
        }

        var (playing, transcoding, unknown) = PlaybackUse.Of(sessions, itemId, _time.GetUtcNow().UtcDateTime);
        if (playing > 0)
        {
            refusals.Add(Refuse(
                FileRefusals.Playing,
                playing == 1
                    ? "It is playing in a session; its file can't be written while it plays."
                    : string.Create(CultureInfo.InvariantCulture, $"It is playing in {playing} sessions; its file can't be written while it plays.")));
        }

        if (transcoding > 0)
        {
            refusals.Add(Refuse(FileRefusals.Transcoding, "Jellyfin is transcoding it for a session."));
        }
        else if (unknown > 0)
        {
            refusals.Add(Refuse(FileRefusals.Transcoding, "Jellyfin is converting a file for a session that hasn't said what it plays, so Track Names can't tell which file it reads; try again when it's done."));
        }
    }

    /// <summary>
    /// Gets the free space an MP4 write needs: it copies the file beside itself, so the file's size and 1 % more, and
    /// 1 GiB to spare.
    /// </summary>
    /// <param name="size">The file's size.</param>
    /// <returns>The bytes.</returns>
    public static long SpaceNeeded(long size) => (long)Math.Ceiling(size * 1.01) + (1L << 30);

    /// <summary>
    /// Gets the free space of a folder's drive, as the check reads it (a test's own).
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The free bytes; null when it can't be told.</returns>
    public long? FreeSpace(string folder) => _freeSpace(folder);

    // For an MP4: the space a write needs (SpaceNeeded) on its drive.
    private void Space(string path, TrackNamesFileWriteDto result, List<TrackNamesFileRefusalDto> refusals)
    {
        try
        {
            result.SizeBytes = new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Track Names couldn't read a file's size for the rename dialog");
            return;
        }

        result.FreeBytes = _freeSpace(Path.GetDirectoryName(path) ?? path);
        var needed = SpaceNeeded(result.SizeBytes.Value);
        result.NeededBytes = needed;
        var fastStart = false;
        try
        {
            if (Mp4Layout.Read(path) is { } layout)
            {
                fastStart = layout.FastStart;
                result.EncoderTag = Mp4Inventory.ReadEncoder(path, layout) ?? string.Empty;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogDebug(ex, "Track Names couldn't read a file's index for the rename dialog");
        }

        (result.EstimateLowSeconds, result.EstimateHighSeconds) = Mp4Tools.Estimate(result.SizeBytes.Value, fastStart);
        if (result.FreeBytes is { } free && free < needed)
        {
            refusals.Add(Refuse(
                FileRefusals.NotEnoughSpace,
                string.Create(CultureInfo.InvariantCulture, $"Writing a name copies the file: its drive needs {Size(needed)} free (the file's size, 1 % more and 1 GB to spare) and has {Size(free)}.")));
        }
    }

    private static string Size(long bytes)
        => bytes >= 1L << 30
            ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
            : (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
}
