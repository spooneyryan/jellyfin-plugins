namespace Jellyfin.Plugin.TrackNames.Tracks;

/// <summary>
/// How a track compares with a recorded fingerprint (<see cref="TrackFingerprint.Match"/>, <see cref="TrackFingerprint.Check"/>).
/// </summary>
internal enum TrackMatch
{
    /// <summary>The same track with the same title in the file.</summary>
    Same,

    /// <summary>The same track (every field of the fingerprint), but the file's own title changed: written into the
    /// file, by the plugin or by hand.</summary>
    SameTrackNewTitle,

    /// <summary>Another track, or none: the file was replaced or remuxed.</summary>
    Different,

    /// <summary>The track matches, but the file changed and another of its audio tracks matches as well, so the
    /// position can't say which one the name was for. A name isn't put back by itself; the user decides.</summary>
    Ambiguous
}
