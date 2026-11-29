namespace Jellyfin.Plugin.TagCloud.Index;

/// <summary>
/// The index's states, as <see cref="Api.Models.TagCloudStatusDto.State"/> sends them (the settings page's script compares
/// against these words).
/// </summary>
internal static class IndexStates
{
    /// <summary>No build has finished or failed yet.</summary>
    public const string NotBuilt = "NotBuilt";

    /// <summary>A full build is running; the last snapshot, if any, stays in use.</summary>
    public const string Building = "Building";

    /// <summary>The last full build finished.</summary>
    public const string Ready = "Ready";

    /// <summary>The last full build failed; the snapshot before it, if any, stays in use.</summary>
    public const string Failed = "Failed";
}
