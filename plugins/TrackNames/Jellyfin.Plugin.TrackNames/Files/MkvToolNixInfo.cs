namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// MKVToolNix as <see cref="MkvToolNixLocator"/> found it.
/// </summary>
/// <param name="Found">Whether mkvpropedit and mkvmerge are there and mkvpropedit answered its version.</param>
/// <param name="Folder">The folder they are in (or the one with only one of them); null when none was found.</param>
/// <param name="FoundIn">How the folder was found: <see cref="FromSetting"/> or <see cref="FromDefault"/>.</param>
/// <param name="Version">mkvpropedit's version ("96.0").</param>
/// <param name="Problem">Why it can't be used, for the user.</param>
/// <param name="Checking">Whether mkvpropedit's version is still being asked: a later look finds it.</param>
internal sealed record MkvToolNixInfo(bool Found, string? Folder, string? FoundIn, string? Version, string? Problem, bool Checking = false)
{
    /// <summary>The folder set in Settings.</summary>
    public const string FromSetting = "setting";

    /// <summary>A folder MKVToolNix installs itself in (Program Files; /usr/bin or /usr/local/bin).</summary>
    public const string FromDefault = "default";
}
