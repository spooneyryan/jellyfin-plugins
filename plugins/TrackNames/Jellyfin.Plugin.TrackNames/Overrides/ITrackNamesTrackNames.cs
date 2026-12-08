using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Api.Models;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// Names kept in Jellyfin, behind <c>/TrackNames/Items/{id}/Tracks</c>: an item's tracks with their names, saving
/// names, and putting a track's own name back.
/// </summary>
public interface ITrackNamesTrackNames
{
    /// <summary>
    /// Gets an item's audio tracks: what Jellyfin shows, the file's own name, and any kept name with its state; and what
    /// writing a name into the file could do now (read only).
    /// </summary>
    /// <param name="itemId">The item (one version).</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>The tracks.</returns>
    /// <exception cref="Kit.Api.PluginException">404 when there is no such video.</exception>
    Task<TrackNamesItemTracksDto> GetTracksAsync(Guid itemId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves names for some of an item's tracks, in Jellyfin only (the <c>file</c> target comes later). An empty name
    /// leaves its track alone; the file's own title takes the kept name away.
    /// </summary>
    /// <param name="itemId">The item (one version).</param>
    /// <param name="names">The names.</param>
    /// <param name="changedBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>The item's tracks afterwards.</returns>
    /// <exception cref="Kit.Api.PluginException">400 for a name, kind, target or position that can't be taken (nothing is
    /// saved); 404 when there is no such video; 503 when the names can't be saved.</exception>
    Task<TrackNamesItemTracksDto> SaveAsync(Guid itemId, TrackNamesTrackNamesDto? names, Guid? changedBy, CancellationToken cancellationToken);

    /// <summary>
    /// Takes a track's kept name away: Jellyfin shows the file's own name again.
    /// </summary>
    /// <param name="itemId">The item (one version); also one no longer in the library.</param>
    /// <param name="audioPosition">The track's position.</param>
    /// <param name="changedBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>A task.</returns>
    /// <exception cref="Kit.Api.PluginException">404 when the track has no kept name; 503 when it can't be saved.</exception>
    Task ResetAsync(Guid itemId, int audioPosition, Guid? changedBy, CancellationToken cancellationToken);

    /// <summary>
    /// Gets whether items' audio tracks can be renamed, for the item menu: a video with a file of its own and at least one
    /// audio track in it. Reads Jellyfin's database only.
    /// </summary>
    /// <param name="itemIds">The items.</param>
    /// <returns>One answer per item, in the order given.</returns>
    IReadOnlyList<TrackNamesItemEligibilityDto> GetEligibility(IReadOnlyList<Guid> itemIds);
}
