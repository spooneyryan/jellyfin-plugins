namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// Whether a kept name is put back.
/// </summary>
internal enum OverrideState
{
    /// <summary>Put back each time Jellyfin reads the file again.</summary>
    Applied,

    /// <summary>Not put back: the file changed so that the name may no longer fit its track (<see cref="StaleReasons"/>).
    /// The user decides: rename the track again, or reset it.</summary>
    Stale
}
