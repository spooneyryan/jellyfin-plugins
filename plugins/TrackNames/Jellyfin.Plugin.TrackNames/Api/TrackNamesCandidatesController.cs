using System;
using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Candidates;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TrackNames.Api;

/// <summary>
/// The Candidates list, for administrators: the files the scan for unnamed commentary tracks found; "Not a commentary",
/// for one item or a selection; and the dismissed items, which can be taken back.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("TrackNames/Candidates")]
[Produces(MediaTypeNames.Application.Json)]
[KitAbiGate]
[PluginExceptionFilter]
public class TrackNamesCandidatesController : ControllerBase
{
    private readonly ITrackNamesCandidates _candidates;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackNamesCandidatesController"/> class.
    /// </summary>
    /// <param name="candidates">The Candidates list.</param>
    public TrackNamesCandidatesController(ITrackNamesCandidates candidates)
    {
        _candidates = candidates;
    }

    /// <summary>
    /// Gets a page of the candidates, highest score first, with how the last scan went.
    /// </summary>
    /// <param name="startIndex">The first candidate's index; 0 by default.</param>
    /// <param name="limit">How many, from 1 to 500; 100 by default.</param>
    /// <response code="200">The page.</response>
    /// <response code="400">A negative index or a limit outside 1 to 500.</response>
    /// <response code="503">The list's file can't be read.</response>
    /// <returns>The candidates of the page.</returns>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<TrackNamesCandidatesDto> GetTrackNamesCandidates([FromQuery] int? startIndex, [FromQuery] int? limit)
        => Ok(_candidates.GetPage(startIndex, limit));

    /// <summary>
    /// Marks a candidate "Not a commentary": it leaves the list, and no scan lists the item again.
    /// </summary>
    /// <param name="itemId">The candidate's id (the item's).</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <response code="200">Dismissed, now or before.</response>
    /// <response code="404">The item isn't on the list.</response>
    /// <response code="503">The list can't be saved.</response>
    /// <returns>The dismissal.</returns>
    [HttpPost("{itemId}/Dismiss")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<TrackNamesCandidateDismissalDto>> DismissTrackNamesCandidate([FromRoute, Required] Guid itemId, CancellationToken cancellationToken)
        => Ok(await _candidates.DismissAsync(itemId, User.IsApiKey() ? null : User.GetUserId(), cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Marks several candidates "Not a commentary" at once: a selection, or every episode of a series.
    /// </summary>
    /// <param name="request">The items' ids, 1 to 500.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <response code="200">The items dismissed, now or before, and the ids not on the list.</response>
    /// <response code="400">No id, or more than 500.</response>
    /// <response code="503">The list can't be saved.</response>
    /// <returns>What was done.</returns>
    [HttpPost("Dismiss")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<TrackNamesCandidatesDismissResultDto>> DismissTrackNamesCandidates([FromBody, Required] TrackNamesCandidatesDismissDto request, CancellationToken cancellationToken)
        => Ok(await _candidates.DismissAsync(request?.ItemIds, User.IsApiKey() ? null : User.GetUserId(), cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Gets a page of the items marked "Not a commentary", the latest first.
    /// </summary>
    /// <param name="startIndex">The first item's index; 0 by default.</param>
    /// <param name="limit">How many, from 1 to 500; 100 by default.</param>
    /// <response code="200">The page.</response>
    /// <response code="400">A negative index or a limit outside 1 to 500.</response>
    /// <response code="503">The file of the dismissed items can't be read.</response>
    /// <returns>The dismissed items of the page.</returns>
    [HttpGet("Dismissed")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<TrackNamesDismissedDto> GetTrackNamesDismissed([FromQuery] int? startIndex, [FromQuery] int? limit)
        => Ok(_candidates.GetDismissed(startIndex, limit));

    /// <summary>
    /// Takes an item's "Not a commentary" back: the next scan may list it again.
    /// </summary>
    /// <param name="itemId">The item's id.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <response code="204">Taken back.</response>
    /// <response code="404">The item isn't dismissed.</response>
    /// <response code="503">The file of the dismissed items can't be saved.</response>
    /// <returns>No content.</returns>
    [HttpDelete("{itemId}/Dismiss")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult> UndismissTrackNamesCandidate([FromRoute, Required] Guid itemId, CancellationToken cancellationToken)
    {
        await _candidates.UndismissAsync(itemId, User.IsApiKey() ? null : User.GetUserId(), cancellationToken).ConfigureAwait(false);
        return NoContent();
    }
}
