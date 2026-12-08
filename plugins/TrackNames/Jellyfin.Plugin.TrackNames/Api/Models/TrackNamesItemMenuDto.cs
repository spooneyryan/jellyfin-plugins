using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// What the item menu's <b>Rename audio tracks…</b> entry needs (<c>GET /TrackNames/Items/Menu</c>): whether it is on,
/// the name pattern of its dialog's Commentary button, and which of the items asked about it can rename.
/// </summary>
public sealed class TrackNamesItemMenuDto
{
    /// <summary>
    /// Gets or sets a value indicating whether items get the entry (the <c>EnableContextMenu</c> setting).
    /// </summary>
    public bool EnableContextMenu { get; set; }

    /// <summary>
    /// Gets or sets the name the dialog's Commentary button gives (the <c>NamePattern</c> setting, such as
    /// <c>Commentary with {people}</c>).
    /// </summary>
    public string NamePattern { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets one answer per item asked about, in the order asked.
    /// </summary>
    public IReadOnlyList<TrackNamesItemEligibilityDto> Items { get; set; } = [];
}
