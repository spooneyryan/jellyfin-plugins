using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// Runs a program as a child process: no shell, no window, arguments through <c>ArgumentList</c>, below normal priority,
/// the whole process tree killed on a timeout or a cancel, and ended with the server on Windows
/// (<see cref="ChildProcesses"/>).
/// </summary>
internal sealed class ProbeRunner : IProbeRunner
{
    private const int MaxErrorChars = 2000;

    /// <summary>How much of the end of the error output is kept besides its start (ffmpeg's statistics come last).</summary>
    internal const int MaxErrorTailChars = 32 * 1024;

    /// <inheritdoc />
    public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        => RunAsync(program, arguments, null, timeout, cancellationToken);

    /// <inheritdoc />
    public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, TimeSpan timeout, CancellationToken cancellationToken)
        => RunCoreAsync(program, arguments, environment, timeout, null, cancellationToken);

    /// <inheritdoc />
    public Task<ProbeRun> RunWatchedAsync(string program, IReadOnlyList<string> arguments, ProcessWatch watch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(watch);
        return RunCoreAsync(program, arguments, null, watch.Timeout, watch, cancellationToken);
    }

    /// <summary>
    /// Gets the bytes a running process has read and written so far: Windows' <c>GetProcessIoCounters</c> (every read
    /// and write, from the cache too), Linux's <c>rchar</c> and <c>wchar</c> in <c>/proc/&lt;pid&gt;/io</c>.
    /// </summary>
    /// <param name="process">The process.</param>
    /// <returns>The bytes; null where they can't be told.</returns>
    internal static long? IoBytes(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return Files.NativeMethods.GetProcessIoCounters(process.SafeHandle, out var counters)
                    ? (long)Math.Min(counters.ReadTransferCount + counters.WriteTransferCount, long.MaxValue)
                    : null;
            }

            if (OperatingSystem.IsLinux())
            {
                long total = 0;
                var found = 0;
                foreach (var line in File.ReadLines("/proc/" + process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/io"))
                {
                    if ((line.StartsWith("rchar:", StringComparison.Ordinal) || line.StartsWith("wchar:", StringComparison.Ordinal))
                        && long.TryParse(line.AsSpan(6).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var bytes))
                    {
                        total += bytes;
                        found++;
                    }
                }

                return found == 2 ? total : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Exited, or not a system that tells.
        }

        return null;
    }

    private async Task<ProbeRun> RunCoreAsync(string program, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, TimeSpan timeout, ProcessWatch? watch, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(program);
        ArgumentNullException.ThrowIfNull(arguments);
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            ErrorDialog = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            return new ProbeRun(-1, string.Empty, false, ex.Message);
        }

        ChildProcesses.Bind(process);
        TryLowerPriority(process);
        using var timer = new CancellationTokenSource(timeout);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var killed = new StrongBox<bool>();
        var registration = abort.Token.Register(() => killed.Value = TryKill(process));
        var output = ReadCappedAsync(process.StandardOutput, DispositionProbe.MaxOutputChars);
        var error = ReadHeadAndTailAsync(process.StandardError, MaxErrorChars, MaxErrorTailChars);
        using var watching = new CancellationTokenSource();
        var stalled = watch is null ? Task.FromResult(false) : WatchAsync(process, watch, watching.Token);
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            // The kill can end the process before the timer's callback has stored its answer; this waits for the callback.
            await registration.DisposeAsync().ConfigureAwait(false);
            await watching.CancelAsync().ConfigureAwait(false);
        }

        var text = await output.ConfigureAwait(false);
        var (errorText, errorTail) = await error.ConfigureAwait(false);
        var stuck = await stalled.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (stuck && process.ExitCode != 0)
        {
            return new ProbeRun(-1, string.Empty, true, null, Stalled: true);
        }

        return Outcome(process.ExitCode, killed.Value && timer.IsCancellationRequested, text, errorText) with { ErrorTail = errorTail };
    }

    // Reads the process's I/O every interval, reports it, and kills the process when it hasn't moved for the stall time:
    // true when it did. Ends when told (the process exited).
    private static async Task<bool> WatchAsync(Process process, ProcessWatch watch, CancellationToken stop)
    {
        long? last = null;
        var since = Stopwatch.StartNew();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(watch.Interval, stop).ConfigureAwait(false);
                var bytes = IoBytes(process);
                if (bytes is not { } now)
                {
                    continue;
                }

                if (last != now)
                {
                    last = now;
                    since.Restart();
                    try
                    {
                        watch.Progress?.Invoke(now);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // A report must never stop the watch.
                    }
                }
                else if (watch.StallTimeout is { } stall && since.Elapsed >= stall)
                {
                    return TryKill(process);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The process exited.
        }

        return false;
    }

    /// <summary>
    /// Gets a run's result. A run counts as timed out only when the timer killed it: a program that ended by itself just
    /// as the time ran out (exit code 0, or the kill came too late) is a normal run.
    /// </summary>
    /// <param name="exitCode">The exit code.</param>
    /// <param name="killedByTimer">Whether the timer's kill reached a running process.</param>
    /// <param name="output">The output.</param>
    /// <param name="error">The error output.</param>
    /// <returns>The result.</returns>
    internal static ProbeRun Outcome(int exitCode, bool killedByTimer, string output, string error)
        => killedByTimer && exitCode != 0
            ? new ProbeRun(-1, string.Empty, true, null)
            : new ProbeRun(exitCode, output, false, error.Trim());

    // The start of a stream, as ReadCappedAsync, and its last tailMax characters.
    private static async Task<(string Head, string Tail)> ReadHeadAndTailAsync(StreamReader reader, int headMax, int tailMax)
    {
        var head = new StringBuilder();
        var tail = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
        {
            var room = headMax - head.Length;
            if (room > 0)
            {
                head.Append(buffer, 0, Math.Min(room, read));
            }

            tail.Append(buffer, 0, read);
            if (tail.Length > tailMax * 2)
            {
                tail.Remove(0, tail.Length - tailMax);
            }
        }

        if (tail.Length > tailMax)
        {
            tail.Remove(0, tail.Length - tailMax);
        }

        return (head.ToString(), tail.ToString());
    }

    private static async Task<string> ReadCappedAsync(StreamReader reader, int max)
    {
        var builder = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
        {
            // Past the cap the rest is read and dropped, so the child never blocks on a full pipe.
            var room = max - builder.Length;
            if (room > 0)
            {
                builder.Append(buffer, 0, Math.Min(room, read));
            }
        }

        return builder.ToString();
    }

    private static void TryLowerPriority(Process process)
    {
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            // Not permitted here, or it already exited.
        }
    }

    private static bool TryKill(Process process)
    {
        // Runs on the timer's thread, where an exception would take the server down.
        try
        {
            if (process.HasExited)
            {
                return false;
            }

            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception)
        {
            // Already exited, or couldn't be killed.
            return false;
        }
    }
}
