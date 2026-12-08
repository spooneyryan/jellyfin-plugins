using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// The items to mark "Not a commentary" at once, as <c>POST /TrackNames/Candidates/Dismiss</c> takes them: a selection,
/// or every episode of a series.
/// </summary>
public sealed class TrackNamesCandidatesDismissDto
{
    /// <summary>
    /// Gets or sets the items' ids: 1 to 500.
    /// </summary>
    public IReadOnlyList<Guid>? ItemIds { get; set; }
}
