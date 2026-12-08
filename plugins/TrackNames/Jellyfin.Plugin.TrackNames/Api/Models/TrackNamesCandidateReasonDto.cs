namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// Why a track is a candidate: a stable code and the text the list shows.
/// </summary>
public sealed class TrackNamesCandidateReasonDto
{
    /// <summary>
    /// Gets or sets the code: <c>EmptyName</c>, <c>GenericName</c>, <c>KindOnlyName</c>, <c>FewerChannels</c>,
    /// <c>LowerBitRate</c>, <c>SameLanguage</c>, <c>CommentFlag</c> or <c>VisualImpairedFlag</c>.
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the text.
    /// </summary>
    public string Text { get; set; } = string.Empty;
}
