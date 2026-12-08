using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// One file with candidate tracks: one version of an item.
/// </summary>
internal sealed record CandidateRecord
{
    /// <summary>Gets the item's id (the version's: its own file and streams).</summary>
    public Guid ItemId { get; init; }

    /// <summary>Gets the item this file belongs to when it is another version or a part of it (its primary or owner).</summary>
    public Guid? PrimaryItemId { get; init; }

    /// <summary>Gets the item's kind: <c>Movie</c>, <c>Episode</c> or <c>MusicVideo</c>.</summary>
    public string Type { get; init; } = string.Empty;

    /// <summary>Gets the item's name.</summary>
    public string? Name { get; init; }

    /// <summary>Gets the item's year.</summary>
    public int? Year { get; init; }

    /// <summary>Gets an episode's series.</summary>
    public string? SeriesName { get; init; }

    /// <summary>Gets an episode's season number.</summary>
    public int? SeasonNumber { get; init; }

    /// <summary>Gets an episode's number.</summary>
    public int? EpisodeNumber { get; init; }

    /// <summary>Gets the file as Jellyfin last saw it.</summary>
    public FileIdentity? File { get; init; }

    /// <summary>Gets the container.</summary>
    public string? Container { get; init; }

    /// <summary>Gets the file's duration in milliseconds.</summary>
    public long? DurationMs { get; init; }

    /// <summary>Gets when the item was added to the library (the list's order, newest first).</summary>
    public DateTime? AddedUtc { get; init; }

    /// <summary>Gets when a scan first found the item a candidate; kept while it stays one.</summary>
    public DateTime FoundUtc { get; init; }

    /// <summary>Gets the item's score: its highest track score.</summary>
    public int Score { get; init; }

    /// <summary>Gets how many audio tracks of its own the file has.</summary>
    public int AudioTracks { get; init; }

    /// <summary>Gets the candidate tracks, by position.</summary>
    public IReadOnlyList<CandidateTrackRecord> Tracks { get; init; } = [];

    /// <summary>Gets the probe of the file's flags, kept so an unchanged file isn't probed again.</summary>
    public ProbeRecord? Probe { get; init; }

    /// <summary>Gets fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}
