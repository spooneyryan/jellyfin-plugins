namespace Jellyfin.Plugin.UserRatings.Configuration;

/// <summary>
/// What a poster badge would show (<see cref="PluginConfiguration.PosterBadgeContent"/>). Reserved: read only for
/// <c>Capabilities</c>' <c>Display.Posters</c>.
/// </summary>
internal enum PosterBadgeContent
{
    /// <summary>The member average (the default).</summary>
    Average,

    /// <summary>The viewer's own stars.</summary>
    Mine,

    /// <summary>Both.</summary>
    Both
}
