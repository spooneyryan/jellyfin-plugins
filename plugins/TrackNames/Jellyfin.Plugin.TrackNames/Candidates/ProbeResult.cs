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
/// A probe's result.
/// </summary>
/// <param name="Outcome">One of <see cref="ProbeOutcomes"/>.</param>
/// <param name="Flags">The flags, for <see cref="ProbeOutcomes.Ok"/>.</param>
/// <param name="Detail">Why there are none, otherwise.</param>
internal sealed record ProbeResult(string Outcome, FileFlags? Flags, string? Detail);
