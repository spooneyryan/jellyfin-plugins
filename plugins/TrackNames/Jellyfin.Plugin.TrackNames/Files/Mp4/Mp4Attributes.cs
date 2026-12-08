using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// What an MP4 file's copy takes over from the original, since it is a new file: on Windows the attributes (hidden,
/// archive, not indexed, …) and the creation time (<c>ReplaceFile</c> keeps the creation time, the access rules and
/// the alternate streams itself); on Linux the permissions, and the owner and group when the server's account may set
/// them (only root may give a file to another user). What couldn't be kept is said.
/// </summary>
internal sealed record Mp4Attributes
{
    /// <summary>Gets the Windows attributes; null elsewhere.</summary>
    public FileAttributes? Windows { get; init; }

    /// <summary>Gets the creation time on Windows; null elsewhere.</summary>
    public DateTime? CreatedUtc { get; init; }

    /// <summary>Gets the permission bits on Linux; null elsewhere.</summary>
    public int? UnixMode { get; init; }

    /// <summary>Gets the owner's user id on Linux; null elsewhere.</summary>
    public int? Owner { get; init; }

    /// <summary>Gets the group id on Linux; null elsewhere.</summary>
    public int? Group { get; init; }

    /// <summary>
    /// Reads a file's attributes.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>Its attributes, as far as they can be read.</returns>
    public static Mp4Attributes Of(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(path);
            return new Mp4Attributes { Windows = info.Attributes, CreatedUtc = info.CreationTimeUtc };
        }

        int? mode = null;
        try
        {
            mode = (int)File.GetUnixFileMode(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Not told.
        }

        var (owner, group) = OwnerOf(path);
        return new Mp4Attributes { UnixMode = mode, Owner = owner, Group = group };
    }

    /// <summary>
    /// Gives a file (the copy) these attributes, as far as it can be done. Never throws.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>What couldn't be kept, in words; empty when everything was.</returns>
    public IReadOnlyList<string> ApplyTo(string path)
    {
        var missed = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (Windows is { } attributes)
                {
                    // Read-only files are refused before the copy; the others are kept as they were.
                    File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly & ~FileAttributes.Directory);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                missed.Add("its attributes (" + ex.Message + ")");
            }

            try
            {
                if (CreatedUtc is { } created)
                {
                    File.SetCreationTimeUtc(path, created);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                missed.Add("its creation time (" + ex.Message + ")");
            }

            return missed;
        }

        if (UnixMode is { } mode)
        {
            try
            {
                File.SetUnixFileMode(path, (UnixFileMode)mode);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
            {
                missed.Add("its permissions (" + ex.Message + ")");
            }
        }
        else
        {
            missed.Add("its permissions (they couldn't be read)");
        }

        if (Owner is { } owner && Group is { } group && OperatingSystem.IsLinux())
        {
            try
            {
                if (OwnerOf(path) != (owner, group) && NativeMethods.Chown(path, owner, group) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (NativeMethods.Chown(path, -1, group) == 0)
                    {
                        missed.Add(Say($"its owner (user {owner}; the server's account may not give a file to another user, error {error})"));
                    }
                    else
                    {
                        missed.Add(Say($"its owner and group (user {owner}, group {group}; error {error})"));
                    }
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                missed.Add("its owner and group (" + ex.Message + ")");
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            missed.Add("its owner and group (they couldn't be read)");
        }

        return missed;
    }

    // Linux's statx: the owner (stx_uid, offset 20) and group (stx_gid, offset 24), asked with STATX_UID | STATX_GID.
    private static (int? Owner, int? Group) OwnerOf(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return (null, null);
        }

        try
        {
            var buffer = new byte[256];
            if (NativeMethods.Statx(-100, path, 0, 0x18, buffer) != 0 || (BinaryPrimitives.ReadUInt32LittleEndian(buffer) & 0x18) != 0x18)
            {
                return (null, null);
            }

            return ((int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(20)), (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(24)));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return (null, null);
        }
    }

    private static string Say(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
