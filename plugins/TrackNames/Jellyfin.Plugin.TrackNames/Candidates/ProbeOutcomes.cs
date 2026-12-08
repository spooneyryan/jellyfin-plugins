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
/// A probe's outcomes, as stored.
/// </summary>
internal static class ProbeOutcomes
{
    /// <summary>Read.</summary>
    public const string Ok = "Ok";

    /// <summary>Not a local file that exists (a missing drive, a URL, a disc folder).</summary>
    public const string NotAFile = "NotAFile";

    /// <summary>A file on a network share or a mapped network drive: not probed in this version, so the scan never waits
    /// on the network.</summary>
    public const string NotLocal = "NotLocal";

    /// <summary>Jellyfin's ffprobe wasn't found.</summary>
    public const string NoProbe = "NoProbe";

    /// <summary>ffprobe failed.</summary>
    public const string Failed = "Failed";

    /// <summary>ffprobe ran too long and was stopped.</summary>
    public const string TimedOut = "TimedOut";

    /// <summary>The file's audio tracks aren't the ones Jellyfin stored.</summary>
    public const string Mismatch = "Mismatch";
}
