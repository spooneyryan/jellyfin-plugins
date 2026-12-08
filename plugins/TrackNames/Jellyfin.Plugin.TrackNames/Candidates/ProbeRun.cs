using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// One run's result.
/// </summary>
/// <param name="ExitCode">The exit code (-1 when killed or not started).</param>
/// <param name="Output">The standard output, at most <see cref="DispositionProbe.MaxOutputChars"/>.</param>
/// <param name="TimedOut">Whether it was killed for running too long.</param>
/// <param name="Error">The last of its error output, or why it didn't start.</param>
/// <param name="Stalled">Whether it was killed for doing no I/O for its watch's stall time (<see cref="ProcessWatch"/>;
/// <paramref name="TimedOut"/> too).</param>
/// <param name="ErrorTail">The end of its error output, at most <see cref="ProbeRunner.MaxErrorTailChars"/> (ffmpeg's
/// statistics come last); null when not kept.</param>
internal sealed record ProbeRun(int ExitCode, string Output, bool TimedOut, string? Error, bool Stalled = false, string? ErrorTail = null);
