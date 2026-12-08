using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Api.Models;

namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// The history behind <c>/TrackNames/History</c>: every change, the newest first, and Undo.
/// </summary>
public interface ITrackNamesHistory
{
    /// <summary>
    /// Gets a page of the history, the newest change first.
    /// </summary>
    /// <param name="startIndex">The first entry's index; 0 when null.</param>
    /// <param name="limit">How many; <c>100</c> when null, at most <c>500</c>.</param>
    /// <param name="itemId">Only this item's changes, when given.</param>
    /// <returns>The page.</returns>
    /// <exception cref="Kit.Api.PluginException">400 for a negative index or a limit outside 1 to 500; 503 when the
    /// history can't be read.</exception>
    TrackNamesHistoryDto GetPage(int? startIndex, int? limit, Guid? itemId);

    /// <summary>
    /// Undoes a change the way it was made: a name in Jellyfin is put back as it was; a "Not a commentary" is taken
    /// back. The undo is an entry of its own.
    /// </summary>
    /// <param name="entryId">The entry's id.</param>
    /// <param name="undoneBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>The undo's entry.</returns>
    /// <exception cref="Kit.Api.PluginException">404 for no such entry; 409 when it can't be undone, saying why (its
    /// <c>code</c> is one of the refusals: the track changed since, it was undone already, a change in the file);
    /// 503 when the change can't be saved.</exception>
    Task<TrackNamesHistoryEntryDto> UndoAsync(Guid entryId, Guid? undoneBy, CancellationToken cancellationToken);
}
