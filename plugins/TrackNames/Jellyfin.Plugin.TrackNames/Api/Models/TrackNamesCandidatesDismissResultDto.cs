using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// What <c>POST /TrackNames/Candidates/Dismiss</c> did.
/// </summary>
public sealed class TrackNamesCandidatesDismissResultDto
{
    /// <summary>
    /// Gets or sets the items dismissed, now or before.
    /// </summary>
    public IReadOnlyList<TrackNamesCandidateDismissalDto> Items { get; set; } = [];

    /// <summary>
    /// Gets or sets the ids that are neither on the list nor dismissed; nothing was done with them.
    /// </summary>
    public IReadOnlyList<Guid> NotFound { get; set; } = [];
}
