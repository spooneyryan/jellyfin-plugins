using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// A page of the history, as <c>GET /TrackNames/History</c> answers it, the newest change first.
/// </summary>
public sealed class TrackNamesHistoryDto
{
    /// <summary>
    /// Gets or sets the entries on this page.
    /// </summary>
    public IReadOnlyList<TrackNamesHistoryEntryDto> Items { get; set; } = [];

    /// <summary>
    /// Gets or sets how many entries there are in all (of the item, when one was asked for).
    /// </summary>
    public int TotalRecordCount { get; set; }

    /// <summary>
    /// Gets or sets the index of the first entry on this page.
    /// </summary>
    public int StartIndex { get; set; }
}
