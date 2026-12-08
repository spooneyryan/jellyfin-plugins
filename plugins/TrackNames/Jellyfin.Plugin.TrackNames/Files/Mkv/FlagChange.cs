namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// What a change does to a track's commentary flag (<c>FlagCommentary</c>).
/// </summary>
internal enum FlagChange
{
    /// <summary>Leaves it as it is.</summary>
    Keep,

    /// <summary>Sets it: <c>--set flag-commentary=1</c>.</summary>
    Set,

    /// <summary>Clears it: <c>--set flag-commentary=0</c>.</summary>
    Clear,

    /// <summary>Removes the element: <c>--delete flag-commentary</c>.</summary>
    Remove
}
