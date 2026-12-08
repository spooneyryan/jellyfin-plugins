using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// Tells on Linux whether a path is on a network file system, from the kernel's list of mounts
/// (<c>/proc/self/mountinfo</c>): the mount whose folder is the longest one holding the path, and its file system's type.
/// Only that list is read, never the path or the mount, so a server that doesn't answer holds nothing up. (.NET's
/// <c>DriveInfo.DriveType</c> asks each mount with <c>statfs</c>, which waits on a hard NFS mount whose server is gone.)
/// </summary>
/// <remarks>
/// <para>On the network: the kernel's network file systems (NFS, SMB and CIFS, 9p, AFS, Ceph, GlusterFS, Lustre and the
/// like: <see cref="IsNetworkFileSystem"/>), an automount point (<c>autofs</c>, as .NET counts it: almost always a share;
/// once mounted, the mount on top of it decides), the FUSE file systems that reach a server (<c>fuse.sshfs</c>,
/// <c>fuse.rclone</c>, <c>fuse.s3fs</c> and others), and any other FUSE mount whose source names a server
/// (<c>user@host:/path</c>, <c>https://...</c>). Everything else is a local disk: ext4, XFS, Btrfs, ZFS, NTFS or exFAT
/// through FUSE (<c>fuseblk</c>), a mergerfs pool of local disks, Docker's overlay. A bind mount, a Docker volume
/// included, shows the type of the file system it comes from, so a folder bound in from an NFS share counts as one.</para>
/// <para>A mount over another on the same folder hides it: the later line wins. The path is compared as written, after
/// its <c>.</c> and <c>..</c> parts are taken out by name; a symbolic link above the path's library folder isn't followed
/// (as a junction isn't on Windows).</para>
/// </remarks>
internal static class Mounts
{
    /// <summary>The kernel's list of this process's mounts.</summary>
    public const string MountInfoPath = "/proc/self/mountinfo";

    /// <summary>How long a list read stays in use: mounts change rarely, and a scan asks for every file.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

    // The kernel's own network file systems, and the ones a share is mounted with.
    private static readonly FrozenSet<string> NetworkTypes = new[]
    {
        "nfs", "nfs4", "cifs", "smb3", "smb2", "smb", "smbfs", "ncp", "ncpfs", "9p", "afs", "kafs", "openafs", "coda",
        "ceph", "glusterfs", "lustre", "gpfs", "ocfs2", "gfs", "gfs2", "beegfs", "fhgfs", "orangefs", "pvfs2", "panfs",
        "snfs", "acfs", "ibrix", "wekafs", "autofs", "davfs", "sshfs", "afpfs", "vboxsf", "vmhgfs", "prl_fs"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // FUSE file systems (fuse.<name>) that reach a server.
    private static readonly FrozenSet<string> NetworkFuse = new[]
    {
        "sshfs", "rclone", "s3fs", "gcsfuse", "goofys", "blobfuse", "blobfuse2", "davfs", "davfs2", "curlftpfs", "ftpfs",
        "httpfs", "httpfs2", "smbnetfs", "afpfs", "afpfs-ng", "glusterfs", "ceph", "ceph-fuse", "cephfs", "juicefs",
        "seaweedfs", "weed", "moosefs", "mfs", "lizardfs", "cvmfs", "cvmfs2", "onedriver", "google-drive-ocamlfuse",
        "vmhgfs-fuse", "nfs", "fuse-nfs", "gvfsd-fuse"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static Snapshot? _snapshot;

    /// <summary>
    /// Gets the type of the drive or mount a path is on, for <c>DispositionProbe.IsNetworkPath</c>: on Linux, given a
    /// full path, the type of the mount that holds it (<see cref="TypeOf(string, IReadOnlyList{Mount}?)"/>, the list at
    /// most <see cref="CacheFor"/> old); elsewhere, given a drive's root (<c>C:\</c>), .NET's answer, which Windows gives
    /// from its own table of drives without connecting to a share. <see cref="DriveType.Unknown"/> when it can't be told.
    /// </summary>
    /// <param name="pathOrRoot">The full path (Linux) or the drive's root (Windows).</param>
    /// <returns>The type.</returns>
    public static DriveType DriveTypeOf(string pathOrRoot)
    {
        if (OperatingSystem.IsLinux())
        {
            return TypeOf(pathOrRoot, Current());
        }

        try
        {
            return new DriveInfo(pathOrRoot).DriveType;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return DriveType.Unknown;
        }
    }

    /// <summary>
    /// Gets the type of the mount that holds a full path: <see cref="DriveType.Network"/> for a network file system
    /// (see the remarks), <see cref="DriveType.Fixed"/> for any other; <see cref="DriveType.Unknown"/> when there is no
    /// list of mounts, the path isn't a path from <c>/</c>, or no mount holds it.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="mounts">The mounts, in the kernel's order; null when they couldn't be read.</param>
    /// <returns>The type.</returns>
    public static DriveType TypeOf(string path, IReadOnlyList<Mount>? mounts)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (mounts is null || mounts.Count == 0 || !path.StartsWith('/'))
        {
            return DriveType.Unknown;
        }

        return Containing(Normalize(path), mounts) is { } mount
            ? IsNetwork(mount) ? DriveType.Network : DriveType.Fixed
            : DriveType.Unknown;
    }

    /// <summary>
    /// Gets the mount that holds a path: of the mounts whose folder is the path or one of its parent folders, the one
    /// with the longest folder, the later of two on the same folder (mounted over it).
    /// </summary>
    /// <param name="path">A path from <c>/</c>, without <c>.</c> or <c>..</c> parts.</param>
    /// <param name="mounts">The mounts, in the kernel's order.</param>
    /// <returns>The mount, or null.</returns>
    public static Mount? Containing(string path, IReadOnlyList<Mount> mounts)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(mounts);
        Mount? best = null;
        var bestLength = -1;
        foreach (var mount in mounts)
        {
            var folder = mount.MountPoint.Length > 1 ? mount.MountPoint.TrimEnd('/') : mount.MountPoint;
            if (Holds(folder, path) && folder.Length >= bestLength)
            {
                best = mount;
                bestLength = folder.Length;
            }
        }

        return best;
    }

    /// <summary>
    /// Gets whether a mount reaches a server: its type, or for a FUSE mount of a type not known to be either, its source.
    /// </summary>
    /// <param name="mount">The mount.</param>
    /// <returns>Whether it does.</returns>
    public static bool IsNetwork(Mount mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        if (IsNetworkFileSystem(mount.FileSystem))
        {
            return true;
        }

        var type = mount.FileSystem;
        return (type.Equals("fuse", StringComparison.OrdinalIgnoreCase) || type.StartsWith("fuse.", StringComparison.OrdinalIgnoreCase)
                || type.StartsWith("fuse3.", StringComparison.OrdinalIgnoreCase))
            && (mount.Source.Contains("://", StringComparison.Ordinal) || mount.Source.Contains('@', StringComparison.Ordinal)
                || mount.Source.StartsWith("sshfs#", StringComparison.Ordinal));
    }

    /// <summary>
    /// Gets whether a file system's type, as the list of mounts names it, is a network file system.
    /// </summary>
    /// <param name="type">The type, such as <c>nfs4</c> or <c>fuse.sshfs</c>.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsNetworkFileSystem(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (NetworkTypes.Contains(type))
        {
            return true;
        }

        var dot = type.IndexOf('.', StringComparison.Ordinal);
        return dot > 0
            && (type[..dot].Equals("fuse", StringComparison.OrdinalIgnoreCase) || type[..dot].Equals("fuse3", StringComparison.OrdinalIgnoreCase))
            && NetworkFuse.Contains(type[(dot + 1)..]);
    }

    /// <summary>
    /// Reads the lines of <c>/proc/self/mountinfo</c>: the mount's folder (the fifth field), and after the <c>-</c> that
    /// ends the optional fields, the file system's type and the source. The kernel writes a space, a tab, a line break
    /// and a backslash in them as <c>\040</c>, <c>\011</c>, <c>\012</c> and <c>\134</c>. A line that doesn't read is
    /// left out.
    /// </summary>
    /// <param name="mountInfo">The file's text.</param>
    /// <returns>The mounts, in the file's order.</returns>
    public static IReadOnlyList<Mount> Parse(string mountInfo)
    {
        ArgumentNullException.ThrowIfNull(mountInfo);
        var mounts = new List<Mount>();
        foreach (var line in mountInfo.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length < 10)
            {
                continue;
            }

            var separator = Array.IndexOf(fields, "-", 6);
            if (separator < 0 || separator + 1 >= fields.Length || !fields[4].StartsWith('/'))
            {
                continue;
            }

            mounts.Add(new Mount(
                Unescape(fields[4]),
                Unescape(fields[separator + 1]),
                separator + 2 < fields.Length ? Unescape(fields[separator + 2]) : string.Empty));
        }

        return mounts;
    }

    /// <summary>
    /// Reads the list of mounts now.
    /// </summary>
    /// <param name="file">The file; <see cref="MountInfoPath"/> by default.</param>
    /// <returns>The mounts; null when the file can't be read or lists none.</returns>
    public static IReadOnlyList<Mount>? Read(string file = MountInfoPath)
    {
        try
        {
            var mounts = Parse(File.ReadAllText(file));
            return mounts.Count > 0 ? mounts : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Takes a path's <c>.</c> and <c>..</c> parts and doubled slashes out by name, as Linux reads them (nothing on the
    /// disk is looked at): <c>/mnt/disk/../nas/a.mkv</c> is <c>/mnt/nas/a.mkv</c>.
    /// </summary>
    /// <param name="path">A path from <c>/</c>.</param>
    /// <returns>The path.</returns>
    internal static string Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (part != ".")
            {
                parts.Add(part);
            }
        }

        return "/" + string.Join('/', parts);
    }

    private static bool Holds(string folder, string path)
        => folder == "/"
            || (path.StartsWith(folder, StringComparison.Ordinal) && (path.Length == folder.Length || path[folder.Length] == '/'));

    private static IReadOnlyList<Mount>? Current()
    {
        var now = Environment.TickCount64;
        var snapshot = Volatile.Read(ref _snapshot);
        if (snapshot is null || now - snapshot.ReadAt > (long)CacheFor.TotalMilliseconds || now < snapshot.ReadAt)
        {
            snapshot = new Snapshot(now, Read());
            Volatile.Write(ref _snapshot, snapshot);
        }

        return snapshot.Mounts;
    }

    private static string Unescape(string field)
    {
        if (!field.Contains('\\', StringComparison.Ordinal))
        {
            return field;
        }

        var text = new StringBuilder(field.Length);
        for (var i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && i + 3 < field.Length && IsOctal(field[i + 1]) && IsOctal(field[i + 2]) && IsOctal(field[i + 3]))
            {
                text.Append((char)(((field[i + 1] - '0') * 64) + ((field[i + 2] - '0') * 8) + (field[i + 3] - '0')));
                i += 3;
            }
            else
            {
                text.Append(field[i]);
            }
        }

        return text.ToString();
    }

    private static bool IsOctal(char c) => c is >= '0' and <= '7';

    private sealed record Snapshot(long ReadAt, IReadOnlyList<Mount>? Mounts);
}
