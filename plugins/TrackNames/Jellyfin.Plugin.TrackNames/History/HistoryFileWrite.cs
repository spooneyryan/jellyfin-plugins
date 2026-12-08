using System;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// What a change written into a file did there, for History and its Undo: the job, the track by its UID, its name in
/// the file before and after, and its commentary flag.
/// </summary>
internal sealed record HistoryFileWrite
{
    /// <summary>Gets the file job that wrote it.</summary>
    public Guid JobId { get; init; }

    /// <summary>Gets the track's UID in the file (<c>mkvmerge -J</c>), in decimal.</summary>
    public string? Uid { get; init; }

    /// <summary>Gets the track's name in the file before; null when it had none.</summary>
    public string? OldFileName { get; init; }

    /// <summary>Gets the track's name in the file after; null when it has none (an undo of a track that had none).</summary>
    public string? NewFileName { get; init; }

    /// <summary>Gets the kind named with it (<c>commentary</c>, ...), when one was.</summary>
    public string? Kind { get; init; }

    /// <summary>Gets the commentary flag before the write: null when the file didn't have the element.</summary>
    public bool? FlagBefore { get; init; }

    /// <summary>Gets the commentary flag after the write: null when the file doesn't have the element.</summary>
    public bool? FlagAfter { get; init; }

    /// <summary>Gets the file before the write.</summary>
    public FileIdentity? FileBefore { get; init; }

    /// <summary>Gets the file after the write.</summary>
    public FileIdentity? FileAfter { get; init; }
}
