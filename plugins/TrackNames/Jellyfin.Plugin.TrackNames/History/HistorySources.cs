namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// Where an audit-log entry came from, as stored and sent.
/// </summary>
internal static class HistorySources
{
    /// <summary>An administrator (or an API key) made the change.</summary>
    public const string Manual = "manual";

    /// <summary>Track Names made it itself, after Jellyfin read a file again.</summary>
    public const string System = "system";

    /// <summary>Reserved: an AI proposal an administrator approved.</summary>
    public const string AiReviewed = "ai-reviewed";

    /// <summary>Reserved: an AI proposal applied by itself.</summary>
    public const string AiAutomatic = "ai-automatic";
}
