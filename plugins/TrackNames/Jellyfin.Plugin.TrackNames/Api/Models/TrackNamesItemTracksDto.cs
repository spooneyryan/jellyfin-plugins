using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// An item's audio tracks: what Jellyfin shows, the file's own names, and the names kept in Jellyfin.
/// </summary>
public sealed class TrackNamesItemTracksDto
{
    /// <summary>
    /// Gets or sets the item's id (one version: one file).
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the item's name.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets the file's path.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>
    /// Gets or sets the container as Jellyfin stored it (<c>mkv</c>, <c>mov,mp4,m4a,3gp,3g2,mj2</c>, ...).
    /// </summary>
    public string? Container { get; set; }

    /// <summary>
    /// Gets or sets what writing a name into the file could do now (Part 2), read only; null when it wasn't checked.
    /// </summary>
    public TrackNamesFileWriteDto? FileWrite { get; set; }

    /// <summary>
    /// Gets or sets the item's file job that is queued or running; after a save with the <c>file</c> target, the job
    /// it queued. Null for none.
    /// </summary>
    public TrackNamesFileJobDto? FileJob { get; set; }

    /// <summary>
    /// Gets or sets the file's own audio tracks by position, then any kept name for a position the file no longer has.
    /// </summary>
    public IReadOnlyList<TrackNamesItemTrackDto> Tracks { get; set; } = [];
}
