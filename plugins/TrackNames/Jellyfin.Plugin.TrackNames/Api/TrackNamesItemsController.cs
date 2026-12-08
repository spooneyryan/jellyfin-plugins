using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Settings;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TrackNames.Api;

/// <summary>
/// An item's audio tracks and the names kept for them in Jellyfin, for administrators: list them, save names, and
/// reset a track to the file's own name; and what the item menu's entry needs.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("TrackNames/Items")]
[Produces(MediaTypeNames.Application.Json)]
[KitAbiGate]
[PluginExceptionFilter]
public class TrackNamesItemsController : ControllerBase
{
    /// <summary>The largest body: 64 KB.</summary>
    internal const long MaxBodyBytes = 64 * 1024;

    /// <summary>The most items one <c>Menu</c> request asks about.</summary>
    internal const int MaxMenuIds = 100;

    private readonly ITrackNamesTrackNames _names;
    private readonly ITrackNamesSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackNamesItemsController"/> class.
    /// </summary>
    /// <param name="names">The kept names.</param>
    /// <param name="settings">The settings, for the item menu.</param>
    public TrackNamesItemsController(ITrackNamesTrackNames names, ITrackNamesSettings settings)
    {
        _names = names;
        _settings = settings;
    }

    /// <summary>
    /// Gets what the item menu's <b>Rename audio tracks…</b> entry needs: whether it is on (<c>EnableContextMenu</c>), the
    /// name its dialog's Commentary button gives (<c>NamePattern</c>), and for each item asked about whether its tracks
    /// can be renamed: a video with a file of its own and at least one audio track in it. Reads Jellyfin's database only.
    /// </summary>
    /// <param name="ids">The item ids, comma-separated: none (the settings only) to 100.</param>
    /// <response code="200">The settings and one answer per id, in the order asked.</response>
    /// <response code="400">More than 100 ids, one that isn't an id, or the option given twice.</response>
    /// <returns>What the entry needs.</returns>
    [HttpGet("Menu")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<TrackNamesItemMenuDto> GetTrackNamesItemMenu([FromQuery] string? ids)
    {
        if (Request.Query.TryGetValue(nameof(ids), out var given) && given.Count > 1)
        {
            throw PluginException.Invalid("The option 'ids' was given more than once; give it once (a list is comma-separated).");
        }

        var parsed = ParseIds(ids);
        var settings = _settings.Read();
        return Ok(new TrackNamesItemMenuDto
        {
            EnableContextMenu = settings.EnableContextMenu,
            NamePattern = settings.NamePattern,
            Items = parsed.Count == 0 ? [] : _names.GetEligibility(parsed)
        });
    }

    /// <summary>
    /// Gets an item's audio tracks: what Jellyfin shows, the file's own name, and any name kept in Jellyfin with its
    /// state; and, read only, what writing a name into the file could do now (<c>FileWrite</c>: the container,
    /// MKVToolNix for an MKV file, the size and free space for an MP4, and the reasons a write is ruled out now).
    /// </summary>
    /// <param name="itemId">The item's id (one version of a movie or episode).</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <response code="200">The tracks.</response>
    /// <response code="404">There is no video with that id.</response>
    /// <returns>The item's audio tracks.</returns>
    [HttpGet("{itemId}/Tracks")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TrackNamesItemTracksDto>> GetTrackNamesItemTracks([FromRoute, Required] Guid itemId, CancellationToken cancellationToken)
        => Ok(await _names.GetTracksAsync(itemId, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Saves names for some of an item's audio tracks: <c>{ "Tracks": [{ "AudioPosition": 2, "Name": "...", "Kind":
    /// "commentary", "Target": "jellyfin" }] }</c>. The <c>jellyfin</c> target keeps the names in Jellyfin; the
    /// <c>file</c> target writes them into an MKV file by a file job (<c>FileJob</c> in the answer; follow it at
    /// <c>GET /TrackNames/Jobs/{jobId}</c>). An empty name leaves its track alone; the file's own title takes the kept
    /// name away.
    /// </summary>
    /// <param name="itemId">The item's id (one version).</param>
    /// <param name="names">The names.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <response code="200">Saved; the item's tracks afterwards.</response>
    /// <response code="202">A write into the file is queued (<c>FileJob</c>); the item's tracks as they are now.</response>
    /// <response code="400">A name, kind, target or position that can't be taken, saying which; nothing is saved.</response>
    /// <response code="404">There is no video with that id.</response>
    /// <response code="409">The file can't be written now (<c>Code</c> says why: <c>Playing</c>, <c>HardLinked</c>,
    /// <c>NotEnoughSpace</c>, <c>JobRunning</c>, ...); nothing is saved.</response>
    /// <response code="503">The names can't be saved.</response>
    /// <returns>The item's audio tracks after the save.</returns>
    [HttpPost("{itemId}/Tracks")]
    [RequestSizeLimit(MaxBodyBytes)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<TrackNamesItemTracksDto>> SaveTrackNamesItemTracks([FromRoute, Required] Guid itemId, [FromBody, Required] TrackNamesTrackNamesDto names, CancellationToken cancellationToken)
    {
        var saved = await _names.SaveAsync(itemId, names, User.IsApiKey() ? null : User.GetUserId(), cancellationToken).ConfigureAwait(false);
        return saved.FileJob is not null ? Accepted(saved) : Ok(saved);
    }

    /// <summary>
    /// Resets a track to the file's own name: the name kept in Jellyfin goes.
    /// </summary>
    /// <param name="itemId">The item's id (one version); also one no longer in the library.</param>
    /// <param name="audioPosition">The track's position among the file's own audio tracks, from 1.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <response code="204">Reset.</response>
    /// <response code="404">The track has no kept name.</response>
    /// <response code="503">The change can't be saved.</response>
    /// <returns>No content.</returns>
    [HttpDelete("{itemId}/Tracks/{audioPosition}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult> ResetTrackNamesItemTrack([FromRoute, Required] Guid itemId, [FromRoute, Required] int audioPosition, CancellationToken cancellationToken)
    {
        await _names.ResetAsync(itemId, audioPosition, User.IsApiKey() ? null : User.GetUserId(), cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Reads a comma-separated list of item ids (with or without dashes): none to <see cref="MaxMenuIds"/>, each once.
    /// </summary>
    /// <param name="ids">The list, or null.</param>
    /// <returns>The ids, in the order given, without repeats.</returns>
    /// <exception cref="PluginException">400 for too many ids or one that isn't an id.</exception>
    internal static IReadOnlyList<Guid> ParseIds(string? ids)
    {
        var parts = (ids ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > MaxMenuIds)
        {
            throw PluginException.Invalid(string.Create(CultureInfo.InvariantCulture, $"Ask about {MaxMenuIds} items at most."));
        }

        var parsed = new List<Guid>(parts.Length);
        foreach (var part in parts)
        {
            if (!Guid.TryParse(part, CultureInfo.InvariantCulture, out var id) || id == Guid.Empty)
            {
                throw PluginException.Invalid("'" + (part.Length > 40 ? part[..40] + "…" : part) + "' isn't an item id.");
            }

            if (!parsed.Contains(id))
            {
                parsed.Add(id);
            }
        }

        return parsed;
    }
}
