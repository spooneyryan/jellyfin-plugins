namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// One track's change in a file job.
/// </summary>
public sealed class TrackNamesFileJobTrackDto
{
    /// <summary>
    /// Gets or sets the track's position among the file's own audio tracks, from 1.
    /// </summary>
    public int AudioPosition { get; set; }

    /// <summary>
    /// Gets or sets the name written into the file; null removes the track's name (an undo of a track that had none).
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets the track's name in the file before, once the job checked the file.
    /// </summary>
    public string? OldName { get; set; }

    /// <summary>
    /// Gets or sets the kind, when one was chosen.
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>
    /// Gets or sets the commentary flag after the write: true set, false cleared, null not there; the same as before when
    /// the job doesn't change it.
    /// </summary>
    public bool? CommentaryFlag { get; set; }
}
