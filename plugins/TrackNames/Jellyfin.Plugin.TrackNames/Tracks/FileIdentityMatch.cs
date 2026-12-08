namespace Jellyfin.Plugin.TrackNames.Tracks;

/// <summary>
/// How a file compares with the identity recorded for it (<see cref="FileIdentity.Compare"/>).
/// </summary>
internal enum FileIdentityMatch
{
    /// <summary>The same path, size and last-write time.</summary>
    Same,

    /// <summary>Another path with the same size and last-write time: the file was moved.</summary>
    Moved,

    /// <summary>Another size or last-write time: the file was replaced, or written to.</summary>
    Changed,

    /// <summary>The size or the time is missing on one side.</summary>
    Unknown
}
