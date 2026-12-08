using System;
using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.History;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TrackNames.Api;

/// <summary>
/// The history, for administrators: every change to a track's name and every "Not a commentary", the newest first, and
/// Undo.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("TrackNames/History")]
[Produces(MediaTypeNames.Application.Json)]
[KitAbiGate]
[PluginExceptionFilter]
public class TrackNamesHistoryController : ControllerBase
{
    private readonly ITrackNamesHistory _history;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackNamesHistoryController"/> class.
    /// </summary>
    /// <param name="history">The history.</param>
    public TrackNamesHistoryController(ITrackNamesHistory history)
    {
        _history = history;
    }

    /// <summary>
    /// Gets a page of the history, the newest change first.
    /// </summary>
    /// <param name="startIndex">The first entry's index; 0 by default.</param>
    /// <param name="limit">How many, from 1 to 500; 100 by default.</param>
    /// <param name="itemId">Only this item's changes (one version), when given.</param>
    /// <response code="200">The page.</response>
    /// <response code="400">A negative index or a limit outside 1 to 500.</response>
    /// <response code="503">The history's file can't be read.</response>
    /// <returns>The entries of the page.</returns>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<TrackNamesHistoryDto> GetTrackNamesHistory([FromQuery] int? startIndex, [FromQuery] int? limit, [FromQuery] Guid? itemId)
        => Ok(_history.GetPage(startIndex, limit, itemId));

    /// <summary>
    /// Undoes a change the way it was made: a name kept in Jellyfin is put back as it was, a "Not a commentary" is taken
    /// back. The undo is an entry of its own.
    /// </summary>
    /// <param name="entryId">The entry's id.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <response code="200">Undone; the undo's entry.</response>
    /// <response code="404">There is no such entry.</response>
    /// <response code="409">It can't be undone; the message says why and <c>code</c> names it (<c>RenamedSince</c>,
    /// <c>ResetSince</c>, <c>Stale</c>, <c>TrackChanged</c>, <c>FileTitleChanged</c>, <c>NotInLibrary</c>,
    /// <c>AlreadyUndone</c>, <c>NotUndoable</c>, <c>DismissalChanged</c>, <c>FileNotAvailable</c>).</response>
    /// <response code="503">The change can't be saved.</response>
    /// <returns>The undo's entry.</returns>
    [HttpPost("{entryId}/Undo")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<TrackNamesHistoryEntryDto>> UndoTrackNamesHistoryEntry([FromRoute, Required] Guid entryId, CancellationToken cancellationToken)
        => Ok(await _history.UndoAsync(entryId, User.IsApiKey() ? null : User.GetUserId(), cancellationToken).ConfigureAwait(false));
}
