namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// The kinds of track the plugin names, as stored and sent: the same words the AI research will use.
/// </summary>
internal static class TrackKinds
{
    /// <summary>A commentary track.</summary>
    public const string Commentary = "commentary";

    /// <summary>An audio description for the blind and visually impaired.</summary>
    public const string AudioDescription = "audio-description";

    /// <summary>The film's music alone.</summary>
    public const string IsolatedScore = "isolated-score";
}
