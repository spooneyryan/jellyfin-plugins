namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// What one of the MP4 swap's three names holds, told by the file's fingerprint (<see cref="Mp4Layout.Fingerprint"/>).
/// </summary>
internal enum Mp4FileState
{
    /// <summary>No file has the name.</summary>
    Missing,

    /// <summary>The original, as it was before the copy.</summary>
    Original,

    /// <summary>The checked copy with the new names.</summary>
    Copy,

    /// <summary>Another file, or one that can't be read: never deleted, renamed or written over.</summary>
    Other
}
