namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// A name for one audio track.
/// </summary>
public sealed class TrackNamesTrackNameDto
{
    /// <summary>
    /// Gets or sets the track's position among the file's own audio tracks, from 1.
    /// </summary>
    public int AudioPosition { get; set; }

    /// <summary>
    /// Gets or sets the name: 1 to 120 characters after trimming, one line, no <c>/</c> or <c>\</c>. Empty leaves the
    /// track as it is; the file's own title takes the kept name away.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets the kind: <c>commentary</c>, <c>audio-description</c>, <c>isolated-score</c>, or none.
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>
    /// Gets or sets where the name goes: <c>jellyfin</c> (the default: Jellyfin only) or <c>file</c> (into the media
    /// file: an MKV file, by a file job). One request's tracks all go to the same target.
    /// </summary>
    public string? Target { get; set; }
}
