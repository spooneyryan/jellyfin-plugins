using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// One file with candidate tracks: one version of an item.
/// </summary>
public sealed class TrackNamesCandidateDto
{
    /// <summary>
    /// Gets or sets the candidate's id: the item's (the version's) id, which <c>POST .../Dismiss</c> takes.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the item this file belongs to when it is another version or a part of it.
    /// </summary>
    public Guid? PrimaryItemId { get; set; }

    /// <summary>
    /// Gets or sets the item's kind: <c>Movie</c>, <c>Episode</c> or <c>MusicVideo</c>.
    /// </summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the item's name.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets the item's year.
    /// </summary>
    public int? Year { get; set; }

    /// <summary>
    /// Gets or sets an episode's series.
    /// </summary>
    public string? SeriesName { get; set; }

    /// <summary>
    /// Gets or sets an episode's season number.
    /// </summary>
    public int? SeasonNumber { get; set; }

    /// <summary>
    /// Gets or sets an episode's number.
    /// </summary>
    public int? EpisodeNumber { get; set; }

    /// <summary>
    /// Gets or sets the file's path.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>
    /// Gets or sets the container.
    /// </summary>
    public string? Container { get; set; }

    /// <summary>
    /// Gets or sets the file's duration in milliseconds.
    /// </summary>
    public long? DurationMs { get; set; }

    /// <summary>
    /// Gets or sets when the item was added to the library.
    /// </summary>
    public DateTime? AddedUtc { get; set; }

    /// <summary>
    /// Gets or sets when a scan first found it a candidate.
    /// </summary>
    public DateTime FoundUtc { get; set; }

    /// <summary>
    /// Gets or sets the item's score: its highest track score. 0 is a bare candidate; each piece of evidence adds to it.
    /// </summary>
    public int Score { get; set; }

    /// <summary>
    /// Gets or sets how many audio tracks of its own the file has.
    /// </summary>
    public int AudioTracks { get; set; }

    /// <summary>
    /// Gets or sets whether the file's flags were read: <c>Ok</c>, or why not (<c>NotAFile</c>, <c>NoProbe</c>,
    /// <c>Failed</c>, <c>TimedOut</c>, <c>Mismatch</c>); null when it wasn't probed.
    /// </summary>
    public string? FlagsRead { get; set; }

    /// <summary>
    /// Gets or sets the candidate tracks.
    /// </summary>
    public IReadOnlyList<TrackNamesCandidateTrackDto> Tracks { get; set; } = [];
}
