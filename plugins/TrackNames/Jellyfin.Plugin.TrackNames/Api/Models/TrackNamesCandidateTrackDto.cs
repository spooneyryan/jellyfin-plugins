using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// One candidate track, and why.
/// </summary>
public sealed class TrackNamesCandidateTrackDto
{
    /// <summary>
    /// Gets or sets the track's position among the file's own audio tracks, from 1.
    /// </summary>
    public int AudioPosition { get; set; }

    /// <summary>
    /// Gets or sets Jellyfin's stream index at the scan.
    /// </summary>
    public int StreamIndex { get; set; }

    /// <summary>
    /// Gets or sets the name Jellyfin showed at the scan; null when the track has none.
    /// </summary>
    public string? Title { get; set; }

    /// <summary>
    /// Gets or sets the codec.
    /// </summary>
    public string? Codec { get; set; }

    /// <summary>
    /// Gets or sets the channels.
    /// </summary>
    public int? Channels { get; set; }

    /// <summary>
    /// Gets or sets the language.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>
    /// Gets or sets the bit rate, in bits per second.
    /// </summary>
    public int? BitRate { get; set; }

    /// <summary>
    /// Gets or sets the track's score.
    /// </summary>
    public int Score { get; set; }

    /// <summary>
    /// Gets or sets the kind the evidence names: <c>commentary</c>, <c>audio-description</c> or <c>isolated-score</c>; null
    /// when it names none or several.
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>
    /// Gets or sets the reasons, the one that makes it a candidate first.
    /// </summary>
    public IReadOnlyList<TrackNamesCandidateReasonDto> Reasons { get; set; } = [];
}
