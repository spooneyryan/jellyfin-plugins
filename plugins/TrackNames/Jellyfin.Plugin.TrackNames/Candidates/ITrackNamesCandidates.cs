using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Api.Models;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// The Candidates list behind <c>/TrackNames/Candidates</c>: the last scan's candidates, a page at a time; "Not a
/// commentary", one item or many; and the dismissed items, which can be taken back.
/// </summary>
public interface ITrackNamesCandidates
{
    /// <summary>
    /// Gets a page of the candidates, highest score first.
    /// </summary>
    /// <param name="startIndex">The first candidate's index; 0 when null.</param>
    /// <param name="limit">How many; <c>100</c> when null, at most <c>500</c>.</param>
    /// <returns>The page.</returns>
    /// <exception cref="Kit.Api.PluginException">400 for a negative index or a limit outside 1 to 500.</exception>
    TrackNamesCandidatesDto GetPage(int? startIndex, int? limit);

    /// <summary>
    /// Marks an item "Not a commentary": it leaves the list and no scan lists it again.
    /// </summary>
    /// <param name="itemId">The candidate's id.</param>
    /// <param name="dismissedBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the store.</param>
    /// <returns>The dismissal.</returns>
    /// <exception cref="Kit.Api.PluginException">404 when the item is neither a candidate nor dismissed; 503 when the
    /// list can't be saved.</exception>
    Task<TrackNamesCandidateDismissalDto> DismissAsync(Guid itemId, Guid? dismissedBy, CancellationToken cancellationToken);

    /// <summary>
    /// Marks several items "Not a commentary" at once.
    /// </summary>
    /// <param name="itemIds">The candidates' ids: 1 to 500; repeats count once.</param>
    /// <param name="dismissedBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the store.</param>
    /// <returns>The dismissals, and the ids that are neither candidates nor dismissed.</returns>
    /// <exception cref="Kit.Api.PluginException">400 for no id or more than 500; 503 when the list can't be saved.</exception>
    Task<TrackNamesCandidatesDismissResultDto> DismissAsync(IReadOnlyList<Guid>? itemIds, Guid? dismissedBy, CancellationToken cancellationToken);

    /// <summary>
    /// Gets a page of the dismissed items, the latest dismissal first.
    /// </summary>
    /// <param name="startIndex">The first item's index; 0 when null.</param>
    /// <param name="limit">How many; <c>100</c> when null, at most <c>500</c>.</param>
    /// <returns>The page.</returns>
    /// <exception cref="Kit.Api.PluginException">400 for a negative index or a limit outside 1 to 500.</exception>
    TrackNamesDismissedDto GetDismissed(int? startIndex, int? limit);

    /// <summary>
    /// Takes an item's "Not a commentary" back: the next scan may list it again.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="undoneBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the store.</param>
    /// <returns>A task.</returns>
    /// <exception cref="Kit.Api.PluginException">404 when the item isn't dismissed.</exception>
    Task UndismissAsync(Guid itemId, Guid? undoneBy, CancellationToken cancellationToken);
}
