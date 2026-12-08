using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// One candidate track.
/// </summary>
internal sealed record CandidateTrackRecord
{
    /// <summary>Gets the track's position among the file's own audio tracks, from 1.</summary>
    public int AudioPosition { get; init; }

    /// <summary>Gets Jellyfin's stream index at the scan.</summary>
    public int StreamIndex { get; init; }

    /// <summary>Gets the name Jellyfin showed at the scan (null when none).</summary>
    public string? Title { get; init; }

    /// <summary>Gets the codec.</summary>
    public string? Codec { get; init; }

    /// <summary>Gets the channels.</summary>
    public int? Channels { get; init; }

    /// <summary>Gets the language.</summary>
    public string? Language { get; init; }

    /// <summary>Gets the bit rate.</summary>
    public int? BitRate { get; init; }

    /// <summary>Gets the score.</summary>
    public int Score { get; init; }

    /// <summary>Gets the kind the evidence names (<see cref="TrackKinds"/>), or null.</summary>
    public string? Kind { get; init; }

    /// <summary>Gets the reasons.</summary>
    public IReadOnlyList<CandidateReason> Reasons { get; init; } = [];

    /// <summary>Gets fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}
