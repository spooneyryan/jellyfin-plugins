using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// One item's kept names: the file they were given for, and each renamed track.
/// </summary>
internal sealed record OverrideItemRecord
{
    /// <summary>Gets the item's name when it was last renamed, for the lists and the log (an episode's with its series').</summary>
    public string? Name { get; init; }

    /// <summary>Gets the file the names belong to: its path, size and last-write time as Jellyfin last read it.</summary>
    public FileIdentity File { get; init; } = new(null, null, null);

    /// <summary>Gets the renamed tracks, by audio position.</summary>
    public IReadOnlyList<OverrideTrackRecord> Tracks { get; init; } = [];

    /// <summary>Gets when the item left the library; null while it is there. An orphaned record waits
    /// <see cref="OverrideRules.OrphanDays"/> days for the item to come back, at the same path or moved.</summary>
    public DateTime? OrphanedUtc { get; init; }

    /// <summary>Gets fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }

    /// <summary>
    /// Gets the track at a position.
    /// </summary>
    /// <param name="audioPosition">The position, from 1.</param>
    /// <returns>The track, or null.</returns>
    public OverrideTrackRecord? Track(int audioPosition) => Tracks.FirstOrDefault(t => t.AudioPosition == audioPosition);

    /// <summary>
    /// Gets a copy with one track replaced, added, or (null) removed, in position order.
    /// </summary>
    /// <param name="audioPosition">The position.</param>
    /// <param name="track">The track; null removes it.</param>
    /// <returns>The new record.</returns>
    public OverrideItemRecord WithTrack(int audioPosition, OverrideTrackRecord? track)
    {
        var tracks = Tracks.Where(t => t.AudioPosition != audioPosition).ToList();
        if (track is not null)
        {
            tracks.Add(track);
        }

        return this with { Tracks = tracks.OrderBy(t => t.AudioPosition).ToList() };
    }
}
