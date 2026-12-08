namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// A name to keep in Jellyfin for one track, already checked (<see cref="TrackNameRules"/>).
/// </summary>
/// <param name="AudioPosition">The track's position among the file's own audio tracks, from 1.</param>
/// <param name="Name">The name, trimmed.</param>
/// <param name="Kind">The kind, or null.</param>
internal sealed record TrackNameChange(int AudioPosition, string Name, string? Kind);
