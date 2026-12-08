using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Diagnostics;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Settings;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TrackNames.Api;

/// <summary>
/// Track Names' admin endpoints: Diagnostics and the settings.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("TrackNames/Admin")]
[Produces(MediaTypeNames.Application.Json)]
[KitAbiGate]
[PluginExceptionFilter]
public class TrackNamesAdminController : ControllerBase
{
    /// <summary>The largest settings body: 64 KB.</summary>
    internal const long MaxSettingsBytes = 64 * 1024;

    private readonly IKitDiagnostics _diagnostics;
    private readonly ITrackNamesSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackNamesAdminController"/> class.
    /// </summary>
    /// <param name="diagnostics">The kit's diagnostics.</param>
    /// <param name="settings">The settings.</param>
    public TrackNamesAdminController(IKitDiagnostics diagnostics, ITrackNamesSettings settings)
    {
        _diagnostics = diagnostics;
        _settings = settings;
    }

    /// <summary>
    /// Gets the plugin's diagnostics, its health: <c>PluginVersion</c>, <c>KitVersion</c>, <c>Abi</c> (the Jellyfin line
    /// the build is for and whether it runs), the kit's entries, and <c>Settings</c> (whether an Anthropic API key is set,
    /// never the key).
    /// </summary>
    /// <response code="200">The diagnostics, as JSON.</response>
    /// <returns>The diagnostics.</returns>
    [HttpGet("Diagnostics")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IDictionary<string, object?>> GetTrackNamesDiagnostics() => Ok(_diagnostics.Describe());

    /// <summary>
    /// Gets the settings. Of the Anthropic API key only whether one is set: the key is never sent back.
    /// </summary>
    /// <response code="200">The settings.</response>
    /// <returns>The settings, without the key.</returns>
    [HttpGet("Settings")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<TrackNamesSettingsDto> GetTrackNamesSettings() => Ok(_settings.Read());

    /// <summary>
    /// Changes the settings: each field given replaces the saved one, a field left out keeps it. A new
    /// <c>AnthropicApiKey</c> replaces the saved key and <c>ClearAnthropicApiKey</c> removes it; the answer says only
    /// whether one is set.
    /// </summary>
    /// <param name="change">The fields to change.</param>
    /// <response code="200">The settings as saved.</response>
    /// <response code="400">A value the settings can't take, saying which; nothing is saved.</response>
    /// <returns>The saved settings, without the key.</returns>
    [HttpPost("Settings")]
    [RequestSizeLimit(MaxSettingsBytes)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<TrackNamesSettingsDto> SaveTrackNamesSettings([FromBody, Required] TrackNamesSettingsChangeDto change)
        => Ok(_settings.Change(change, User.IsApiKey() ? null : User.GetUserId()));
}
