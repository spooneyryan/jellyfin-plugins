using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// One renamed track: the name kept in Jellyfin, and what tells its track again after Jellyfin reads the file anew.
/// </summary>
internal sealed record OverrideTrackRecord
{
    /// <summary>Gets the track's position among the file's own audio tracks, from 1.</summary>
    public int AudioPosition { get; init; }

    /// <summary>Gets the track as it was named: its fingerprint, with the file's own title (<see cref="FileTitle"/>).</summary>
    public required TrackFingerprint Fingerprint { get; init; }

    /// <summary>Gets the name Jellyfin shows instead of the file's.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the kind (<c>commentary</c>, <c>audio-description</c>, <c>isolated-score</c>), when known.</summary>
    public string? Kind { get; init; }

    /// <summary>Gets where the name came from: <see cref="OverrideSources.Manual"/> for now.</summary>
    public string Source { get; init; } = OverrideSources.Manual;

    /// <summary>Gets the administrator who named it; null for an API key.</summary>
    public Guid? ChangedBy { get; init; }

    /// <summary>Gets when it was named. With <see cref="Name"/> it tells a later rename from this one.</summary>
    public DateTime ChangedUtc { get; init; }

    /// <summary>Gets whether the name is put back (<see cref="OverrideState.Applied"/>) or waits for the user
    /// (<see cref="OverrideState.Stale"/>).</summary>
    public OverrideState State { get; init; } = OverrideState.Applied;

    /// <summary>Gets why it is stale: one of <see cref="StaleReasons"/>.</summary>
    public string? StaleReason { get; init; }

    /// <summary>Gets what differed, for the log and the lists (the fingerprint's fields, or the file's new title).</summary>
    public string? StaleDetail { get; init; }

    /// <summary>Gets when it went stale.</summary>
    public DateTime? StaleUtc { get; init; }

    /// <summary>Gets fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }

    /// <summary>Gets the file's own title of the track (from the fingerprint), which a reset puts back.</summary>
    [JsonIgnore]
    public string? FileTitle => Fingerprint.FileTitle;

    /// <summary>
    /// Gets whether this is the same naming as another: the same name given at the same time. A change decided against
    /// one naming is never applied to a later one.
    /// </summary>
    /// <param name="other">The other record.</param>
    /// <returns>Whether they are the same naming.</returns>
    public bool SameNaming(OverrideTrackRecord? other)
        => other is not null && other.ChangedUtc == ChangedUtc && string.Equals(other.Name, Name, StringComparison.Ordinal);
}
