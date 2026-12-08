using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// Reads a file's audio flags (<see cref="DispositionProbe"/>).
/// </summary>
internal interface IDispositionProbe
{
    /// <summary>
    /// Probes a file.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="expectedAudioTracks">How many audio tracks of its own Jellyfin says it has.</param>
    /// <param name="cancellationToken">Stops waiting and kills the probe.</param>
    /// <returns>The result.</returns>
    Task<ProbeResult> ProbeAsync(string? path, int expectedAudioTracks, CancellationToken cancellationToken);
}
