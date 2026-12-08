using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// Names for some of an item's audio tracks.
/// </summary>
public sealed class TrackNamesTrackNamesDto
{
    /// <summary>
    /// Gets or sets the names, one per track position.
    /// </summary>
    public IReadOnlyList<TrackNamesTrackNameDto>? Tracks { get; set; }
}
