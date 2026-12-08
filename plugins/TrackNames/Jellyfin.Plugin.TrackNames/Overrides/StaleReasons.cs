namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// Why a kept name went stale, as stored and sent.
/// </summary>
internal static class StaleReasons
{
    /// <summary>The track at the name's position is another track now (codec, channels, language, length, ...), or the
    /// file has no such track: the file was replaced or remuxed.</summary>
    public const string TrackChanged = "TrackChanged";

    /// <summary>The file changed and another of its audio tracks matches the name's track as well, so the position
    /// can't say which one the name was for (two alike commentaries swapped, say).</summary>
    public const string Ambiguous = "Ambiguous";

    /// <summary>The file now gives the track a real name of its own, another than the kept one.</summary>
    public const string FileNamed = "FileNamed";
}
