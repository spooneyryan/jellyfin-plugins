using System;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// The names the audit log keeps for an item: its own (an episode's with its series') and its version's.
/// </summary>
internal static class VersionNames
{
    /// <summary>
    /// Gets an item's name for the lists and the log: an episode's with its series' name before it.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>The name.</returns>
    public static string? ItemName(BaseItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item is Episode { SeriesName: { Length: > 0 } series } ? series + " - " + item.Name : item.Name;
    }

    /// <summary>
    /// Gets a file's version name as Jellyfin words a movie's versions: the file's name without its extension, less the
    /// folder's name and the dashes and spaces after it when it starts with it ("Gladiator (2000) - Extended.mkv" in
    /// "Gladiator (2000)" is "Extended"); the whole name otherwise. A Blu-ray or DVD folder is its folder's name.
    /// </summary>
    /// <param name="path">The file's (or disc folder's) path.</param>
    /// <returns>The name, or null without a path.</returns>
    public static string? Of(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.TrimEnd('\\', '/');
        var name = System.IO.Path.GetFileNameWithoutExtension(trimmed);
        var folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(trimmed) ?? string.Empty);
        if (!string.IsNullOrEmpty(folder) && name.Length > folder.Length && name.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
        {
            var rest = name[folder.Length..].TrimStart(' ', '-');
            if (rest.Trim().Length > 0)
            {
                return rest;
            }
        }

        return name.Length > 0 ? name : null;
    }
}
