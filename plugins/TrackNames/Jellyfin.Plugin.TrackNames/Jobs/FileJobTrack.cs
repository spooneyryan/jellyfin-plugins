using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Overrides;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// One track's change in a file job: the name to write (null removes the name: an undo of a track that had none), its
/// kind, and what the check before the write found: the track's UID, its name and its commentary flag in the file.
/// </summary>
internal sealed record FileJobTrack
{
    /// <summary>Gets the track's position among the file's own audio tracks, from 1.</summary>
    public int AudioPosition { get; init; }

    /// <summary>Gets the name to write; null removes the track's name.</summary>
    public string? Name { get; init; }

    /// <summary>Gets the kind (<c>commentary</c>, ...), when one was chosen.</summary>
    public string? Kind { get; init; }

    /// <summary>Gets what the write does to the commentary flag.</summary>
    public FlagChange Flag { get; init; }

    /// <summary>Gets the name the track must have in the file before an undo: the one the undone write left.</summary>
    public string? ExpectedName { get; init; }

    /// <summary>Gets the track's UID the undone write named; for a write, the one the check found.</summary>
    public string? Uid { get; init; }

    /// <summary>Gets the track's name in the file before the write, as the check found it.</summary>
    public string? OldName { get; init; }

    /// <summary>Gets the commentary flag before the write: null when the file didn't have the element.</summary>
    public bool? FlagBefore { get; init; }

    /// <summary>Gets what Jellyfin showed for the track before the write.</summary>
    public string? ShownBefore { get; init; }

    /// <summary>Gets, for an undo, the name kept in Jellyfin the undone change left (none, or the one an undo kept
    /// again): Jellyfin must keep that one still.</summary>
    public string? KeptAfter { get; init; }

    /// <summary>Gets, for an undo, the name kept in Jellyfin that the undone write let go, to keep again.</summary>
    public OverrideTrackRecord? Keep { get; init; }
}
