using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Candidates;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// The real programs, each run recorded (the program's name and its arguments), so a test can say what never ran.
/// </summary>
internal sealed class RecordingRunner : IProbeRunner
{
    private readonly ProbeRunner _real = new();
    private readonly ConcurrentQueue<(string Program, IReadOnlyList<string> Arguments)> _runs = new();

    /// <summary>Gets the runs so far: the program's name without its extension, and its arguments.</summary>
    public IReadOnlyList<(string Program, IReadOnlyList<string> Arguments)> Runs => _runs.ToList();

    /// <summary>
    /// Gets the names of the programs run so far, in order.
    /// </summary>
    /// <returns>The names.</returns>
    public IReadOnlyList<string> Programs() => Runs.Select(r => r.Program).ToList();

    public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Record(program, arguments);
        return _real.RunAsync(program, arguments, timeout, cancellationToken);
    }

    public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Record(program, arguments);
        return _real.RunAsync(program, arguments, environment, timeout, cancellationToken);
    }

    public Task<ProbeRun> RunWatchedAsync(string program, IReadOnlyList<string> arguments, ProcessWatch watch, CancellationToken cancellationToken)
    {
        Record(program, arguments);
        return _real.RunWatchedAsync(program, arguments, watch, cancellationToken);
    }

    private void Record(string program, IReadOnlyList<string> arguments)
        => _runs.Enqueue((Path.GetFileNameWithoutExtension(program), arguments.ToList()));
}
