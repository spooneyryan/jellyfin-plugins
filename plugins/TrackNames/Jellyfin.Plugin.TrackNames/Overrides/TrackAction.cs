namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// What becomes of a kept name when Jellyfin reads its file again (<see cref="OverrideRules.Decide"/>).
/// </summary>
internal enum TrackAction
{
    /// <summary>Nothing: a stale name stays stale and isn't put back.</summary>
    Keep,

    /// <summary>The name is put back.</summary>
    Apply,

    /// <summary>The file now gives the track this very name, so the kept one is no longer needed and goes.</summary>
    Drop,

    /// <summary>The name isn't put back and goes stale (<see cref="TrackDecision.StaleReason"/>).</summary>
    Stale
}
