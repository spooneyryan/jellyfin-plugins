using System;

namespace Jellyfin.Plugin.TrackNames.Tracks;

/// <summary>
/// The <see cref="IFileTitleSource"/> that takes every title as the file's own: for streams Jellyfin's probe is about to
/// save, which carry the file's titles.
/// </summary>
internal sealed class NoStoredNames : IFileTitleSource
{
    /// <summary>Gets the instance.</summary>
    public static NoStoredNames Instance { get; } = new();

    /// <inheritdoc />
    public bool TryGetFileTitle(Guid itemId, int audioPosition, string? storedTitle, out string? fileTitle)
    {
        fileTitle = null;
        return false;
    }
}
