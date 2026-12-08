using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// One change in the audit log: a track's name (<see cref="HistoryKinds.Rename"/>, <see cref="HistoryKinds.Reset"/>,
/// and Track Names' own <see cref="HistoryKinds.Stale"/> and <see cref="HistoryKinds.Dropped"/>), or an item's
/// "Not a commentary" (<see cref="HistoryKinds.Dismiss"/>, <see cref="HistoryKinds.Undismiss"/>), or a write into a
/// file that was put back (<see cref="HistoryKinds.Restored"/>). An undo is an entry of its own, with
/// <see cref="UndoOf"/>.
/// </summary>
internal sealed record HistoryEntry
{
    /// <summary>Gets the entry's id.</summary>
    public Guid Id { get; init; }

    /// <summary>Gets when the change was made.</summary>
    public DateTime ChangedUtc { get; init; }

    /// <summary>Gets the administrator who made it; null for an API key or Track Names itself
    /// (<see cref="HistorySources.System"/>).</summary>
    public Guid? ChangedBy { get; init; }

    /// <summary>Gets where the change came from: one of <see cref="HistorySources"/>.</summary>
    public required string Source { get; init; }

    /// <summary>Gets what changed: one of <see cref="HistoryKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>Gets where a name was changed: <see cref="HistoryWhere.Jellyfin"/> (or, with the file writers,
    /// <see cref="HistoryWhere.File"/>); null for a dismissal.</summary>
    public string? Where { get; init; }

    /// <summary>Gets the item (one version: one file).</summary>
    public Guid ItemId { get; init; }

    /// <summary>Gets the item's name then (an episode's with its series').</summary>
    public string? ItemName { get; init; }

    /// <summary>Gets the version's name then: what Jellyfin calls the file among a movie's versions
    /// (<see cref="VersionNames"/>).</summary>
    public string? VersionName { get; init; }

    /// <summary>Gets the file's path then.</summary>
    public string? Path { get; init; }

    /// <summary>Gets the track's position among the file's own audio tracks, from 1; null for a dismissal.</summary>
    public int? AudioPosition { get; init; }

    /// <summary>Gets the name Jellyfin showed before.</summary>
    public string? OldName { get; init; }

    /// <summary>Gets the name Jellyfin shows after.</summary>
    public string? NewName { get; init; }

    /// <summary>Gets more about the change: why a name went stale, say.</summary>
    public string? Detail { get; init; }

    /// <summary>Gets the track as it was when its name changed: what an undo checks the track against.</summary>
    public TrackFingerprint? Fingerprint { get; init; }

    /// <summary>Gets the track's kept name before the change; null when it had none. An undo puts it back as it was.</summary>
    public OverrideTrackRecord? Before { get; init; }

    /// <summary>Gets the track's kept name after the change; null when it has none. An undo is refused when the kept name
    /// is no longer this one.</summary>
    public OverrideTrackRecord? After { get; init; }

    /// <summary>Gets the dismissal's time, for a dismissal: an undo takes back only that one.</summary>
    public DateTime? DismissedUtc { get; init; }

    /// <summary>Gets the entry this one undid, for an undo.</summary>
    public Guid? UndoOf { get; init; }

    /// <summary>Gets the entry that undid this one, once undone.</summary>
    public Guid? UndoneBy { get; init; }

    /// <summary>Gets what a change written into the file did there (<see cref="HistoryWhere.File"/>): what an undo of it
    /// writes back and checks.</summary>
    public HistoryFileWrite? FileWrite { get; init; }

    /// <summary>Gets fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }

    /// <summary>
    /// Gets a value indicating whether the entry is one Undo can take back at all (whether the track still allows it is checked then):
    /// a rename or a reset by an administrator in Jellyfin or the file, or a dismissal, not undone yet.
    /// </summary>
    [JsonIgnore]
    public bool Undoable
        => UndoneBy is null
            && !string.Equals(Source, HistorySources.System, StringComparison.Ordinal)
            && (Kind is HistoryKinds.Rename or HistoryKinds.Reset or HistoryKinds.Dismiss);
}
