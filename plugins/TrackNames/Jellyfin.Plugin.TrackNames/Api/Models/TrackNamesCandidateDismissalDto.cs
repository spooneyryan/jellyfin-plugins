using System;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// An item marked "Not a commentary", as <c>POST /TrackNames/Candidates/{id}/Dismiss</c> answers it.
/// </summary>
public sealed class TrackNamesCandidateDismissalDto
{
    /// <summary>
    /// Gets or sets the item's id.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the item's name when it was dismissed.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets when it was dismissed.
    /// </summary>
    public DateTime DismissedUtc { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether it was dismissed before this request.
    /// </summary>
    public bool AlreadyDismissed { get; set; }
}
