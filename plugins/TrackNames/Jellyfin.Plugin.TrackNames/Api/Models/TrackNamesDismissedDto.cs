using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// A page of the items marked "Not a commentary", as <c>GET /TrackNames/Candidates/Dismissed</c> answers it, the latest
/// dismissal first.
/// </summary>
public sealed class TrackNamesDismissedDto
{
    /// <summary>
    /// Gets or sets the dismissed items on this page.
    /// </summary>
    public IReadOnlyList<TrackNamesDismissedItemDto> Items { get; set; } = [];

    /// <summary>
    /// Gets or sets how many items are dismissed in all.
    /// </summary>
    public int TotalRecordCount { get; set; }

    /// <summary>
    /// Gets or sets the index of the first item on this page.
    /// </summary>
    public int StartIndex { get; set; }
}
