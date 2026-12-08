using System;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// One audio track of an item: what Jellyfin shows, the file's own name and any name kept in Jellyfin.
/// </summary>
public sealed class TrackNamesItemTrackDto
{
    /// <summary>
    /// Gets or sets the track's position among the file's own audio tracks, from 1.
    /// </summary>
    public int AudioPosition { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the file has a track at this position; false for a kept name whose
    /// track is gone.
    /// </summary>
    public bool InFile { get; set; }

    /// <summary>
    /// Gets or sets Jellyfin's stream index, when the file has the track.
    /// </summary>
    public int? StreamIndex { get; set; }

    /// <summary>
    /// Gets or sets the codec.
    /// </summary>
    public string? Codec { get; set; }

    /// <summary>
    /// Gets or sets the codec profile.
    /// </summary>
    public string? Profile { get; set; }

    /// <summary>
    /// Gets or sets the number of channels.
    /// </summary>
    public int? Channels { get; set; }

    /// <summary>
    /// Gets or sets the channel layout.
    /// </summary>
    public string? ChannelLayout { get; set; }

    /// <summary>
    /// Gets or sets the language.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>
    /// Gets or sets the bit rate, in bits per second.
    /// </summary>
    public int? BitRate { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the file marks it as its default.
    /// </summary>
    public bool IsDefault { get; set; }

    /// <summary>
    /// Gets or sets the title Jellyfin stores and shows now.
    /// </summary>
    public string? Title { get; set; }

    /// <summary>
    /// Gets or sets the file's own title.
    /// </summary>
    public string? FileTitle { get; set; }

    /// <summary>
    /// Gets or sets the name kept in Jellyfin; null when there is none.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets the kept name's kind: <c>commentary</c>, <c>audio-description</c> or <c>isolated-score</c>.
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>
    /// Gets or sets whether the kept name is put back (<c>Applied</c>) or waits for the user (<c>Stale</c>).
    /// </summary>
    public string? State { get; set; }

    /// <summary>
    /// Gets or sets why a kept name is stale: <c>TrackChanged</c>, <c>Ambiguous</c> or <c>FileNamed</c>.
    /// </summary>
    public string? StaleReason { get; set; }

    /// <summary>
    /// Gets or sets what differed, for a stale kept name.
    /// </summary>
    public string? StaleDetail { get; set; }

    /// <summary>
    /// Gets or sets where the kept name came from: <c>manual</c>.
    /// </summary>
    public string? Source { get; set; }

    /// <summary>
    /// Gets or sets the administrator who gave the kept name; null for an API key.
    /// </summary>
    public Guid? ChangedBy { get; set; }

    /// <summary>
    /// Gets or sets when the kept name was given.
    /// </summary>
    public DateTime? ChangedUtc { get; set; }
}
