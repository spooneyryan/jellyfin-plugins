using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Candidates;

namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// The path checks before a name is written into a file, after Library Maintenance's guards for a move: the form
/// of the path (no device path, no share, mapped network drive or Linux network mount, a full local path), the library
/// folder it is in and whether that is there (the drive mounted), and no link from the library folder down to the file.
/// The form is told without any look at the disk; the library folder is looked at before anything below it.
/// </summary>
internal static class WritePaths
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static char Separator => OperatingSystem.IsWindows() ? '\\' : '/';

    /// <summary>
    /// Gets why a path's form rules out a write, or null when it is a full local path: a device or NT path, a share, a
    /// mapped network drive or a Linux network mount (<see cref="DispositionProbe.IsNetworkPath(string, Func{string, DriveType})"/>:
    /// Windows knows its mappings without connecting, Linux lists its mounts), or not a full path.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="driveType">Gets a drive's type from its root on Windows, a mount's from the path on Linux.</param>
    /// <returns>One of <see cref="FileRefusals"/>, or null.</returns>
    public static string? CheckForm(string? path, Func<string, DriveType> driveType)
    {
        ArgumentNullException.ThrowIfNull(driveType);
        if (string.IsNullOrWhiteSpace(path) || path.Contains("://", StringComparison.Ordinal))
        {
            return FileRefusals.NotFullPath;
        }

        var normalized = path.Replace('/', '\\');
        if ((path.Length >= 2 && path[1] == '?')
            || normalized.StartsWith(@"\\?\", StringComparison.Ordinal)
            || normalized.StartsWith(@"\\.\", StringComparison.Ordinal)
            || normalized.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return FileRefusals.DevicePath;
        }

        if (DispositionProbe.IsNetworkPath(path, driveType))
        {
            return FileRefusals.NetworkPath;
        }

        var full = OperatingSystem.IsWindows()
            ? path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/' && path.IndexOf(':', 2) < 0
            : path[0] == '/';
        return full && IsNormal(path) ? null : FileRefusals.NotFullPath;
    }

    /// <summary>
    /// Gets whether a full path is already in its normal form: <see cref="Path.GetFullPath(string)"/> gives it back
    /// unchanged (either slash on Windows), so it has no <c>.</c> or <c>..</c> parts, no doubled separators, and no part
    /// ending in a dot or a space, which Windows drops.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsNormal(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var given = OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
        if (OperatingSystem.IsWindows() && given.Split('\\').Skip(1).Any(part => part.EndsWith('.') || part.EndsWith(' ')))
        {
            // Windows drops them when it opens the path, so the file opened isn't the one named.
            return false;
        }

        try
        {
            return string.Equals(Path.GetFullPath(given), given, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Gets the library folder a file is in: the deepest of the libraries' folders that holds it.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="locations">The libraries' folders.</param>
    /// <returns>The folder as configured, or null.</returns>
    public static string? LocationOf(string path, IEnumerable<string?> locations)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(locations);
        return locations
            .Where(l => !string.IsNullOrWhiteSpace(l) && IsUnder(path, l!))
            .OrderByDescending(l => Trim(l!).Length)
            .FirstOrDefault();
    }

    /// <summary>
    /// Gets whether a path is below a folder, separator-aware (either slash on Windows) and ignoring case on Windows.
    /// </summary>
    /// <param name="path">A full path.</param>
    /// <param name="folder">The folder.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsUnder(string path, string folder)
    {
        var root = Trim(folder);
        var full = Trim(path);
        return root.Length > 0 && full.Length > root.Length + 1 && full.StartsWith(root, Comparison) && full[root.Length] == Separator;
    }

    /// <summary>
    /// Finds the first link on the way from a library folder down to a file, the folder and the file included, read from
    /// the top with <see cref="File.GetAttributes(string)"/>, which reads a link's own attributes and doesn't follow it;
    /// nothing below a link is read. Every reparse point counts (a junction, a symbolic link, a dedup or cloud
    /// placeholder too), and so does one whose attributes can't be read (it fails closed). A part that isn't there ends
    /// the walk with no link.
    /// </summary>
    /// <param name="location">The library folder.</param>
    /// <param name="path">The file, below it.</param>
    /// <returns>The link's path, or null.</returns>
    public static string? FindLink(string location, string path)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(path);
        foreach (var part in Parts(location, path))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(part);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return part;
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return part;
            }
        }

        return null;
    }

    // The library folder, then each folder below it, then the file.
    private static IEnumerable<string> Parts(string location, string path)
    {
        var root = Trim(location);
        var full = Trim(path);
        if (!IsUnder(full, root))
        {
            yield break;
        }

        yield return root.Length == 2 && root[1] == ':' ? root + Separator : root;
        var current = root;
        foreach (var name in full[(root.Length + 1)..].Split(Separator, StringSplitOptions.RemoveEmptyEntries))
        {
            current = current + Separator + name;
            yield return current;
        }
    }

    private static string Trim(string path)
        => (OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path).TrimEnd(Separator);
}
