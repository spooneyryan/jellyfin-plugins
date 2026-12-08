using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// Runs ffprobe and returns its output.
/// </summary>
internal interface IProbeRunner
{
    /// <summary>
    /// Runs a program and reads its output.
    /// </summary>
    /// <param name="program">The program.</param>
    /// <param name="arguments">Its arguments, each passed as is.</param>
    /// <param name="timeout">How long it may run before it is killed.</param>
    /// <param name="cancellationToken">Kills it and throws.</param>
    /// <returns>Its exit code and output.</returns>
    Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Runs a program with some environment variables of its own and reads its output; a runner that can't set them
    /// runs it without.
    /// </summary>
    /// <param name="program">The program.</param>
    /// <param name="arguments">Its arguments, each passed as is.</param>
    /// <param name="environment">The variables set for it (over Jellyfin's own); null for none.</param>
    /// <param name="timeout">How long it may run before it is killed.</param>
    /// <param name="cancellationToken">Kills it and throws.</param>
    /// <returns>Its exit code and output.</returns>
    Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, TimeSpan timeout, CancellationToken cancellationToken)
        => RunAsync(program, arguments, timeout, cancellationToken);

    /// <summary>
    /// Runs a long program (the MP4 writer's copy, its read check) and reads its output, watched: killed at its time
    /// limit, or when it does no I/O for the watch's stall time, with its bytes read and written reported as it runs. A
    /// runner that can't watch runs it with the time limit only.
    /// </summary>
    /// <param name="program">The program.</param>
    /// <param name="arguments">Its arguments, each passed as is.</param>
    /// <param name="watch">The limits and the progress.</param>
    /// <param name="cancellationToken">Kills it and throws.</param>
    /// <returns>Its exit code and output.</returns>
    Task<ProbeRun> RunWatchedAsync(string program, IReadOnlyList<string> arguments, ProcessWatch watch, CancellationToken cancellationToken)
        => RunAsync(program, arguments, watch.Timeout, cancellationToken);
}
