using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// The folders of the libraries that are turned on and off (a library's <c>Enabled</c> option), to leave out the videos
/// of a library that is turned off. Read by path, since a split movie's further parts and other owned items aren't
/// always filed under their library in the database.
/// </summary>
internal sealed class LibraryFolders
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly string[] _on;
    private readonly string[] _off;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryFolders"/> class.
    /// </summary>
    /// <param name="on">The folders of the libraries turned on.</param>
    /// <param name="off">The folders of the libraries turned off.</param>
    public LibraryFolders(IEnumerable<string?> on, IEnumerable<string?> off)
    {
        _on = Normalize(on);
        _off = Normalize(off);
    }

    /// <summary>Gets folders with no library turned off.</summary>
    public static LibraryFolders None { get; } = new([], []);

    /// <summary>
    /// Reads the libraries' folders.
    /// </summary>
    /// <param name="library">The library manager.</param>
    /// <returns>The folders.</returns>
    public static LibraryFolders Read(ILibraryManager library)
    {
        ArgumentNullException.ThrowIfNull(library);
        var folders = library.GetVirtualFolders() ?? [];
        return new LibraryFolders(
            folders.Where(f => f.LibraryOptions?.Enabled != false).SelectMany(f => f.Locations ?? []),
            folders.Where(f => f.LibraryOptions?.Enabled == false).SelectMany(f => f.Locations ?? []));
    }

    /// <summary>
    /// Gets whether a file is in a library that is turned off, and in no library that is on.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>Whether to leave it out.</returns>
    public bool IsTurnedOff(string? path)
    {
        if (_off.Length == 0 || string.IsNullOrEmpty(path))
        {
            return false;
        }

        var file = Comparable(path);
        return _off.Any(f => file.StartsWith(f, Comparison)) && !_on.Any(f => file.StartsWith(f, Comparison));
    }

    private static string[] Normalize(IEnumerable<string?> folders)
        => folders.Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => Comparable(f!).TrimEnd('/') + "/")
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();

    private static string Comparable(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;
}
