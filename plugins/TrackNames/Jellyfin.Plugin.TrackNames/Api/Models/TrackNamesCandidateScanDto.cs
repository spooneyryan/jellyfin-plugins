using System;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// How a scan for unnamed commentary tracks went.
/// </summary>
public sealed class TrackNamesCandidateScanDto
{
    /// <summary>
    /// Gets or sets when it started.
    /// </summary>
    public DateTime StartedUtc { get; set; }

    /// <summary>
    /// Gets or sets when it ended.
    /// </summary>
    public DateTime FinishedUtc { get; set; }

    /// <summary>
    /// Gets or sets <c>Completed</c>, <c>Cancelled</c> or <c>Failed</c>; after the last two the list is the previous scan's.
    /// </summary>
    public string Outcome { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the files read.
    /// </summary>
    public int Files { get; set; }

    /// <summary>
    /// Gets or sets the audio tracks read.
    /// </summary>
    public int Tracks { get; set; }

    /// <summary>
    /// Gets or sets the files with candidate tracks.
    /// </summary>
    public int Candidates { get; set; }

    /// <summary>
    /// Gets or sets the candidate tracks.
    /// </summary>
    public int CandidateTracks { get; set; }

    /// <summary>
    /// Gets or sets the files left out as "Not a commentary".
    /// </summary>
    public int Dismissed { get; set; }

    /// <summary>
    /// Gets or sets the files probed for their flags.
    /// </summary>
    public int Probed { get; set; }

    /// <summary>
    /// Gets or sets the unchanged files whose earlier probe was used.
    /// </summary>
    public int ProbesReused { get; set; }

    /// <summary>
    /// Gets or sets the probes that gave no flags.
    /// </summary>
    public int ProbesWithoutFlags { get; set; }

    /// <summary>
    /// Gets or sets the files whose streams couldn't be read.
    /// </summary>
    public int ReadErrors { get; set; }

    /// <summary>
    /// Gets or sets the whole scan's time, in milliseconds.
    /// </summary>
    public long TotalMs { get; set; }

    /// <summary>
    /// Gets or sets a failed scan's error.
    /// </summary>
    public string? Error { get; set; }
}
