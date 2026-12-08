using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// A page of the Candidates list, as <c>GET /TrackNames/Candidates</c> answers it: the files the last scan found with
/// tracks that look like an unnamed commentary, audio description or isolated score, highest score first.
/// </summary>
public sealed class TrackNamesCandidatesDto
{
    /// <summary>
    /// Gets or sets the candidates on this page.
    /// </summary>
    public IReadOnlyList<TrackNamesCandidateDto> Items { get; set; } = [];

    /// <summary>
    /// Gets or sets how many candidates there are in all.
    /// </summary>
    public int TotalRecordCount { get; set; }

    /// <summary>
    /// Gets or sets the index of this page's first candidate.
    /// </summary>
    public int StartIndex { get; set; }

    /// <summary>
    /// Gets or sets how many items are marked "Not a commentary".
    /// </summary>
    public int DismissedCount { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a scan is running now.
    /// </summary>
    public bool ScanRunning { get; set; }

    /// <summary>
    /// Gets or sets how the last scan went; null before the first.
    /// </summary>
    public TrackNamesCandidateScanDto? LastScan { get; set; }
}
