namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// Where a name was changed, as stored and sent.
/// </summary>
internal static class HistoryWhere
{
    /// <summary>In Jellyfin only: the stream rows and <c>overrides.json</c>.</summary>
    public const string Jellyfin = "jellyfin";

    /// <summary>In the file, by the file writers (an MKV by mkvpropedit).</summary>
    public const string File = "file";
}
