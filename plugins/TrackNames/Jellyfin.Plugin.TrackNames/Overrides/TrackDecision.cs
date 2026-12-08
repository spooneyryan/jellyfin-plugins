using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// What becomes of one kept name (<see cref="OverrideRules.Decide"/>).
/// </summary>
/// <param name="Record">The kept name it was decided for.</param>
/// <param name="Match">How its track compared (<see cref="TrackFingerprint.Check"/>); <see cref="TrackMatch.Different"/>
/// for a stale name, which isn't compared.</param>
/// <param name="Action">What to do.</param>
/// <param name="Current">The track at the name's position now, when the file has one.</param>
/// <param name="StaleReason">With <see cref="TrackAction.Stale"/>: one of <see cref="StaleReasons"/>.</param>
/// <param name="StaleDetail">With <see cref="TrackAction.Stale"/>: what differed.</param>
/// <param name="NewFileTitle">With <see cref="TrackAction.Apply"/>: the file's own title when it changed to one that
/// says nothing, so the record keeps the file's title as it is now (a reset puts that back).</param>
internal sealed record TrackDecision(
    OverrideTrackRecord Record,
    TrackMatch Match,
    TrackAction Action,
    AudioTrack? Current,
    string? StaleReason = null,
    string? StaleDetail = null,
    string? NewFileTitle = null)
{
    /// <summary>Gets the track's position.</summary>
    public int AudioPosition => Record.AudioPosition;
}
