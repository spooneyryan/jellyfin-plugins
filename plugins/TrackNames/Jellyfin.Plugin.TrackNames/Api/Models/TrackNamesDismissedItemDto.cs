using System;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// An item marked "Not a commentary", on the Dismissed list.
/// </summary>
public sealed class TrackNamesDismissedItemDto
{
    /// <summary>
    /// Gets or sets the item's id.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the item's name when it was dismissed (an episode's with its series').
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets the file's path when it was dismissed.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>
    /// Gets or sets when it was dismissed.
    /// </summary>
    public DateTime DismissedUtc { get; set; }

    /// <summary>
    /// Gets or sets the administrator who dismissed it; null for an API key.
    /// </summary>
    public Guid? DismissedBy { get; set; }
}
