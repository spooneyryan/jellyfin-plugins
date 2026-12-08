using System;

namespace Jellyfin.Plugin.TrackNames.Tracks;

/// <summary>
/// Knows the file's own title of a track whose stored title is a name the plugin keeps in Jellyfin. Once a name is kept
/// in Jellyfin, the stored stream row holds that name, not the file's, so the reader asks here for the file's.
/// </summary>
internal interface IFileTitleSource
{
    /// <summary>
    /// Gets the file's own title of a track whose stored title is the plugin's name for it.
    /// </summary>
    /// <param name="itemId">The item (one version: one file).</param>
    /// <param name="audioPosition">The track's position among the file's own audio tracks, from 1.</param>
    /// <param name="storedTitle">The title Jellyfin stores for the track now: a kept name only counts when it is this one,
    /// since Jellyfin puts the file's own back each time it reads the file.</param>
    /// <param name="fileTitle">The file's own title (null when the file has none).</param>
    /// <returns>True when the stored title is the plugin's name; false when it is the file's own.</returns>
    bool TryGetFileTitle(Guid itemId, int audioPosition, string? storedTitle, out string? fileTitle);
}
