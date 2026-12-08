using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Tracks;

/// <summary>
/// One file's own audio tracks: one version of an item (each version is an item of its own, with its own streams).
/// </summary>
internal sealed record ItemTracks
{
    /// <summary>Gets the item's id: the version's, which is also its media source id.</summary>
    public required Guid ItemId { get; init; }

    /// <summary>Gets the file as Jellyfin last saw it.</summary>
    public required FileIdentity File { get; init; }

    /// <summary>Gets the file's duration in milliseconds (the item's run time), when known.</summary>
    public long? DurationMs { get; init; }

    /// <summary>Gets the container as Jellyfin stored it (<c>mkv</c>, <c>mov,mp4,m4a,3gp,3g2,mj2</c>, ...).</summary>
    public string? Container { get; init; }

    /// <summary>Gets the file's own audio tracks, by <see cref="AudioTrack.AudioPosition"/>; external audio files are left out.</summary>
    public required IReadOnlyList<AudioTrack> Tracks { get; init; }

    /// <summary>
    /// Gets the fingerprint of the track at a position.
    /// </summary>
    /// <param name="audioPosition">The position, from 1.</param>
    /// <returns>The fingerprint, or null when the file has no such track.</returns>
    public TrackFingerprint? Fingerprint(int audioPosition)
        => audioPosition >= 1 && audioPosition <= Tracks.Count ? TrackFingerprint.Of(this, Tracks[audioPosition - 1]) : null;
}
