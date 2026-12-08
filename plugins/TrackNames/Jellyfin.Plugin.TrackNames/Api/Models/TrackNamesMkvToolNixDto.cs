namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// MKVToolNix as Track Names found it: the folder set in Settings, else the folders it installs itself in
/// (<c>%ProgramFiles%\MKVToolNix</c>, then <c>%ProgramFiles(x86)%\MKVToolNix</c> on Windows; <c>/usr/bin</c>, then
/// <c>/usr/local/bin</c> elsewhere). The PATH is never searched.
/// </summary>
public sealed class TrackNamesMkvToolNixDto
{
    /// <summary>
    /// Gets or sets a value indicating whether mkvpropedit and mkvmerge were found and mkvpropedit answered its version.
    /// </summary>
    public bool Found { get; set; }

    /// <summary>
    /// Gets or sets the folder they are in.
    /// </summary>
    public string? Folder { get; set; }

    /// <summary>
    /// Gets or sets how the folder was found: <c>setting</c> or <c>default</c> (where MKVToolNix installs itself).
    /// </summary>
    public string? FoundIn { get; set; }

    /// <summary>
    /// Gets or sets mkvpropedit's version, such as <c>96.0</c>.
    /// </summary>
    public string? Version { get; set; }

    /// <summary>
    /// Gets or sets why it can't be used, when it can't.
    /// </summary>
    public string? Problem { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether mkvpropedit's version is still being asked; a later look shows it.
    /// </summary>
    public bool Checking { get; set; }
}
