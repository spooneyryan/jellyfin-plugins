namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// Why an item's audio tracks can't be renamed, for the item menu (<c>GET /TrackNames/Items/Menu</c>).
/// </summary>
internal static class EligibilityCodes
{
    /// <summary>There is no such item.</summary>
    public const string NotFound = "NotFound";

    /// <summary>The item isn't a video (a series, a season, a folder, a song...).</summary>
    public const string NotVideo = "NotVideo";

    /// <summary>The item has no file: a virtual item, such as a missing episode.</summary>
    public const string NoFile = "NoFile";

    /// <summary>A <c>.strm</c> file or another shortcut: Jellyfin doesn't read its tracks from a file of its own.</summary>
    public const string Shortcut = "Shortcut";

    /// <summary>The file has no audio track.</summary>
    public const string NoAudio = "NoAudio";
}
