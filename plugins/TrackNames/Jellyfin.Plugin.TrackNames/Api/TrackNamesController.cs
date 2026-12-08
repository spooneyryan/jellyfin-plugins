using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TrackNames.Api;

/// <summary>
/// Track Names' static endpoints: the Dashboard page's module and the web client's script.
/// </summary>
[ApiController]
[Authorize]
[Route("TrackNames")]
[KitAbiGate]
[PluginExceptionFilter]
public class TrackNamesController : ControllerBase
{
    private readonly IEmbeddedScript _scripts;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackNamesController"/> class.
    /// </summary>
    /// <param name="scripts">The kit's embedded scripts.</param>
    public TrackNamesController(IEmbeddedScript scripts)
    {
        _scripts = scripts;
    }

    /// <summary>
    /// Gets the Dashboard page's ES module: the kit and the plugin's <c>Web/admin/js</c>, which the page's
    /// <c>TrackNamesJs</c> stub imports and mounts. Anonymous and static, like a ClientScript: it holds no data; every
    /// value the page shows comes from the <c>RequiresElevation</c> API.
    /// </summary>
    /// <response code="200">The module, <c>text/javascript</c>.</response>
    /// <response code="304">The browser's copy is current.</response>
    /// <returns>The module, or 304.</returns>
    [HttpGet("AdminScript")]
    [AllowAnonymous]
    [Produces("text/javascript")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    public IActionResult GetTrackNamesAdminScript() => _scripts.AdminScript();

    /// <summary>
    /// Gets the web client's script: the kit and the plugin's <c>Web/js</c> in one IIFE, which the kit's middleware adds
    /// to <c>index.html</c> while <c>EnableWebUi</c> is on. It adds <b>Rename audio tracks…</b> to the item "⋮" menu of
    /// administrators and opens its dialog. Anonymous and static (the login page loads it too): it holds no data; every
    /// value it shows comes from the <c>RequiresElevation</c> API.
    /// </summary>
    /// <response code="200">The script, <c>text/javascript</c>.</response>
    /// <response code="304">The browser's copy is current.</response>
    /// <returns>The script, or 304.</returns>
    [HttpGet("ClientScript")]
    [AllowAnonymous]
    [Produces("text/javascript")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    public IActionResult GetTrackNamesClientScript() => _scripts.ClientScript();
}
