using System;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// Whether an item's audio tracks can be renamed: a video with a file of its own (not virtual, not a <c>.strm</c> or
/// another shortcut) and at least one audio track in it.
/// </summary>
public sealed class TrackNamesItemEligibilityDto
{
    /// <summary>
    /// Gets or sets the item's id.
    /// </summary>
    public Guid ItemId { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether its audio tracks can be renamed.
    /// </summary>
    public bool Eligible { get; set; }

    /// <summary>
    /// Gets or sets why not: <c>NotFound</c>, <c>NotVideo</c>, <c>NoFile</c>, <c>Shortcut</c> or <c>NoAudio</c>; null when
    /// it can.
    /// </summary>
    public string? Code { get; set; }

    /// <summary>
    /// Gets or sets why not, in words; null when it can.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// Gets or sets the number of audio tracks in the item's file.
    /// </summary>
    public int AudioTracks { get; set; }
}
