using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Jellyfin.Plugin.AccessRoles.Access;

/// <summary>
/// How two libraries' folders are compared, where a library is matched by its folders (the lifecycle's rename backstop,
/// an import's library found here by its folders). Letter case counts where the file system tells it apart (Linux, so
/// Docker), not on Windows or macOS. Apart from letter case the two matches differ on purpose: the lifecycle compares the
/// folders exactly as Jellyfin lists them (<see cref="Same"/>), and an import, whose folders come from another server's
/// export, ignores surrounding white space and every trailing separator (<see cref="Set"/>).
/// </summary>
internal static class LibraryPaths
{
    /// <summary>Gets the comparer for this server's paths.</summary>
    public static StringComparer Comparer { get; } = For(ignoreCase: OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());

    /// <summary>Gets the comparer for paths whose letter case does or doesn't count.</summary>
    /// <param name="ignoreCase">Whether letter case doesn't count.</param>
    /// <returns>The comparer.</returns>
    public static StringComparer For(bool ignoreCase) => ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Gets an import's library folders as a set to compare: blank entries dropped, surrounding white space and every
    /// trailing separator removed.
    /// </summary>
    /// <param name="paths">The folders.</param>
    /// <param name="comparer">The comparer; <see cref="Comparer"/> by default.</param>
    /// <returns>The set.</returns>
    public static HashSet<string> Set(IEnumerable<string>? paths, StringComparer? comparer = null) => (paths ?? [])
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        .ToHashSet(comparer ?? Comparer);

    /// <summary>
    /// Gets whether two libraries have the same folders, as Jellyfin lists them (the lifecycle's rename backstop): the
    /// strings as they are, only letter case per <paramref name="comparer"/>, and at least one folder.
    /// </summary>
    /// <param name="a">One library's folders.</param>
    /// <param name="b">The other's.</param>
    /// <param name="comparer">The comparer; <see cref="Comparer"/> by default.</param>
    /// <returns><c>true</c> when the sets are equal and <paramref name="a"/> isn't empty.</returns>
    public static bool Same(IReadOnlyCollection<string> a, IEnumerable<string> b, StringComparer? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return a.Count > 0 && a.ToHashSet(comparer ?? Comparer).SetEquals(b);
    }
}
