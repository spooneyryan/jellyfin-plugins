using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// What becomes of one item's kept names when Jellyfin reads its file again (<see cref="OverrideRules.Decide"/>).
/// </summary>
/// <param name="ItemId">The item.</param>
/// <param name="Record">The item's record it was decided for.</param>
/// <param name="File">How the file compares with the recorded one.</param>
/// <param name="Current">The file's tracks it was decided on, with their identity.</param>
/// <param name="Tracks">Each kept name's decision, in position order.</param>
internal sealed record OverrideDecision(
    Guid ItemId,
    OverrideItemRecord Record,
    FileIdentityMatch File,
    ItemTracks Current,
    IReadOnlyList<TrackDecision> Tracks)
{
    /// <summary>
    /// Gets the titles to show, by audio position: each name that is put back.
    /// </summary>
    public IReadOnlyDictionary<int, string> Titles
        => Tracks.Where(t => t.Action == TrackAction.Apply && t.Current is not null).ToDictionary(t => t.AudioPosition, t => t.Record.Name);

    /// <summary>Gets a value indicating whether every kept name that was put back before is put back now, and none goes: what a moved file
    /// must show to take its names along.</summary>
    public bool AllApplied => Tracks.All(t => t.Action == TrackAction.Apply || (t.Action == TrackAction.Keep && t.Record.State == OverrideState.Stale));

    /// <summary>Gets a value indicating whether the record has to change: a name goes or goes stale, the file's title moved on, or the file
    /// is another (moved, changed) than the recorded one.</summary>
    public bool ChangesRecord
        => File is FileIdentityMatch.Moved or FileIdentityMatch.Changed
            || Tracks.Any(t => t.Action is TrackAction.Drop || (t.Action == TrackAction.Stale && t.Record.State != OverrideState.Stale) || t.NewFileTitle is not null);
}
