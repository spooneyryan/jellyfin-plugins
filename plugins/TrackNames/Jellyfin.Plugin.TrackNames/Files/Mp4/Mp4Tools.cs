using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Candidates;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// The programs the MP4 writer runs: Jellyfin's own ffmpeg (the copy, and the reads of the original and of the copy that
/// count every stream's packets and bytes) and ffprobe (the headers), each as a child process with its arguments
/// through <c>ArgumentList</c> and <c>-nostdin</c> (<see cref="IProbeRunner"/>). The long runs are watched (<see cref="ProcessWatch"/>): killed at a time limit that
/// grows with the file's size, or when they do no I/O for <see cref="StallTimeout"/>.
/// </summary>
internal sealed class Mp4Tools
{
    /// <summary>The slowest a copy is allowed to be (bytes read per second, the writes besides) before its time limit
    /// stops it: 5 MiB/s, a third of a USB 2 disk reading and writing at once.</summary>
    public const long SlowestCopy = 5L * 1024 * 1024;

    /// <summary>The slowest a read check is allowed to be: 10 MiB/s.</summary>
    public const long SlowestRead = 10L * 1024 * 1024;

    /// <summary>The speeds the time estimate takes, in bytes a second: an ordinary hard disk or a USB disk reads or writes
    /// 100 to 200 MB/s (spike TR-S4; a USB disk read 14.2 GB cold at 118 MB/s), and a copy on the same drive does
    /// both.</summary>
    public const long FastDisk = 200_000_000;

    /// <summary>See <see cref="FastDisk"/>.</summary>
    public const long SlowDisk = 100_000_000;

    /// <summary>How long ffprobe may read a file's headers.</summary>
    public static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How long a copy or a read check may go without reading or writing a byte before it is killed.</summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(3);

    private readonly IProbeRunner _runner;
    private readonly Func<string?> _ffmpeg;
    private readonly Func<string?> _ffprobe;

    /// <summary>
    /// Initializes a new instance of the <see cref="Mp4Tools"/> class.
    /// </summary>
    /// <param name="runner">Runs the programs.</param>
    /// <param name="ffmpeg">Gets Jellyfin's ffmpeg (<c>IMediaEncoder.EncoderPath</c>).</param>
    /// <param name="ffprobe">Gets Jellyfin's ffprobe (<c>IMediaEncoder.ProbePath</c>).</param>
    public Mp4Tools(IProbeRunner runner, Func<string?> ffmpeg, Func<string?> ffprobe)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(ffmpeg);
        ArgumentNullException.ThrowIfNull(ffprobe);
        _runner = runner;
        _ffmpeg = ffmpeg;
        _ffprobe = ffprobe;
    }

    /// <summary>Gets or sets a copy's own time limit, over the one its size gives; a test's shorter one kills it.</summary>
    public TimeSpan? CopyTimeLimit { get; set; }

    /// <summary>Gets Jellyfin's ffmpeg, when known.</summary>
    public string? Ffmpeg => Blank(_ffmpeg());

    /// <summary>Gets Jellyfin's ffprobe, when known.</summary>
    public string? Ffprobe => Blank(_ffprobe());

    /// <summary>
    /// Gets how long a copy may run: 5 minutes, and the file read at <see cref="SlowestCopy"/>, twice when the index is
    /// moved to the front (a second pass). 30 GB: about 1 h 47 min, 3 h 30 min with the second pass; it guards against a
    /// copy that hangs, which the stall limit catches sooner.
    /// </summary>
    /// <param name="size">The file's size.</param>
    /// <param name="fastStart">Whether the index is moved to the front.</param>
    /// <returns>The limit.</returns>
    public static TimeSpan CopyLimit(long size, bool fastStart)
        => TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(Math.Max(0, size) / (double)SlowestCopy * (fastStart ? 2 : 1));

    /// <summary>
    /// Gets how long a full read (of the original before the copy, of the copy after it) may run: 2 minutes, and the file
    /// read at <see cref="SlowestRead"/>. 22.5 GB: about 38 minutes, against about 3 minutes at 118 MB/s.
    /// </summary>
    /// <param name="size">The file's size.</param>
    /// <returns>The limit.</returns>
    public static TimeSpan ReadLimit(long size) => TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(Math.Max(0, size) / (double)SlowestRead);

    /// <summary>
    /// Gets how long a write into an MP4 file should take: the original read through, the copy (it reads and writes the
    /// file, twice with <paramref name="fastStart"/>), and the copy read through, at <see cref="FastDisk"/> to
    /// <see cref="SlowDisk"/>. 30 GB: about 10 to 20 minutes; 22.5 GB: about 8 to 15.
    /// </summary>
    /// <param name="size">The file's size.</param>
    /// <param name="fastStart">Whether the index is moved to the front.</param>
    /// <returns>The shortest and the longest, in seconds.</returns>
    public static (long Low, long High) Estimate(long size, bool fastStart)
    {
        var passes = 1 + (fastStart ? 4 : 2) + 1;
        var bytes = (double)Math.Max(0, size) * passes;
        return ((long)Math.Ceiling(bytes / FastDisk), (long)Math.Ceiling(bytes / SlowDisk));
    }

    /// <summary>
    /// Reads a file's headers with Jellyfin's ffprobe.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Kills it and throws.</param>
    /// <returns>The file; null when ffprobe isn't there or gave no JSON (with why).</returns>
    public async Task<(Mp4Probe? Probe, string? Problem)> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        if (Ffprobe is not { } ffprobe)
        {
            return (null, "Jellyfin's ffprobe isn't known.");
        }

        var run = await _runner.RunAsync(ffprobe, Mp4Probe.Arguments(path), HeaderTimeout, cancellationToken).ConfigureAwait(false);
        var probe = run.ExitCode == 0 ? Mp4Probe.Parse(run.Output) : null;
        return probe is not null
            ? (probe, null)
            : (null, run.TimedOut ? "ffprobe didn't answer in time." : "ffprobe couldn't read the file" + (string.IsNullOrEmpty(run.Error) ? "." : ": " + run.Error));
    }

    /// <summary>
    /// Reads a file whole with Jellyfin's ffmpeg and counts each stream's packets and bytes
    /// (<see cref="Mp4PacketRead.Arguments"/>): one full read, nothing decoded or written.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="size">The file's size, for the time limit and the progress.</param>
    /// <param name="progress">Gets the share read so far, 0 to 1.</param>
    /// <param name="cancellationToken">Kills it and throws.</param>
    /// <returns>Every stream's counts; null when the file couldn't be read whole (with why).</returns>
    public async Task<(IReadOnlyList<Mp4PacketRead>? Streams, string? Problem)> ReadPacketsAsync(string path, long size, Action<double>? progress, CancellationToken cancellationToken)
    {
        if (Ffmpeg is not { } ffmpeg)
        {
            return (null, "Jellyfin's ffmpeg isn't known.");
        }

        var watch = new ProcessWatch(ReadLimit(size), StallTimeout, bytes => progress?.Invoke(Share(bytes, size)));
        var run = await _runner.RunWatchedAsync(ffmpeg, Mp4PacketRead.Arguments(path), watch, cancellationToken).ConfigureAwait(false);
        var streams = run.ExitCode == 0 ? Mp4PacketRead.Parse(run.ErrorTail) : null;
        if (streams is not null)
        {
            return (streams, null);
        }

        return (null, run.Stalled
            ? "ffmpeg read nothing for " + Minutes(StallTimeout) + " and was stopped"
            : run.TimedOut
                ? "ffmpeg didn't read the file through in time and was stopped"
                : "ffmpeg couldn't read the file through" + (run.ExitCode != 0 ? " (exit code " + run.ExitCode.ToString(CultureInfo.InvariantCulture) + ")" : string.Empty) + (LastLine(run.ErrorTail ?? run.Error) is { Length: > 0 } line ? ": " + line : string.Empty));
    }

    /// <summary>
    /// Runs the copy (<see cref="Mp4Edit.Arguments"/>), watched: killed at its time limit (<see cref="CopyLimit"/>, or
    /// <see cref="CopyTimeLimit"/> when that is shorter) or after <see cref="StallTimeout"/> without I/O, or when
    /// Jellyfin stops.
    /// </summary>
    /// <param name="arguments">ffmpeg's arguments.</param>
    /// <param name="size">The original's size.</param>
    /// <param name="fastStart">Whether the index is moved to the front (a second pass).</param>
    /// <param name="progress">Gets the share done so far, 0 to 1.</param>
    /// <param name="cancellationToken">Kills it and throws (Jellyfin stopping).</param>
    /// <returns>Null when ffmpeg ended well; otherwise why not.</returns>
    public async Task<string?> CopyAsync(IReadOnlyList<string> arguments, long size, bool fastStart, Action<double>? progress, CancellationToken cancellationToken)
    {
        if (Ffmpeg is not { } ffmpeg)
        {
            return "Jellyfin's ffmpeg isn't known";
        }

        var limit = CopyLimit(size, fastStart);
        if (CopyTimeLimit is { } set && set < limit)
        {
            limit = set;
        }

        // Each pass reads the file and writes it once.
        var total = Math.Max(1, size) * 2.0 * (fastStart ? 2 : 1);
        var watch = new ProcessWatch(limit, StallTimeout, bytes => progress?.Invoke(Math.Min(1, bytes / total)));
        var run = await _runner.RunWatchedAsync(ffmpeg, arguments, watch, cancellationToken).ConfigureAwait(false);
        if (run.Stalled)
        {
            return "ffmpeg read and wrote nothing for " + Minutes(StallTimeout) + " and was stopped";
        }

        if (run.TimedOut)
        {
            return "ffmpeg didn't finish the copy within " + Minutes(limit) + " and was stopped";
        }

        return run.ExitCode == 0
            ? null
            : "ffmpeg failed (exit code " + run.ExitCode.ToString(CultureInfo.InvariantCulture) + ")" + (string.IsNullOrWhiteSpace(run.Error) ? string.Empty : ": " + run.Error.Trim());
    }

    // ffmpeg's last line that says something (not its closing "Exiting with exit code"); empty for none.
    private static string LastLine(string? text)
        => (text ?? string.Empty).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0 && !l.StartsWith("Exiting with exit code", StringComparison.Ordinal)) ?? string.Empty;

    private static double Share(long bytes, long size) => size <= 0 ? 0 : Math.Min(1, bytes / (double)size);

    private static string Minutes(TimeSpan time)
        => time.TotalMinutes >= 1 ? Math.Round(time.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " minutes" : Math.Round(time.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " seconds";

    private static string? Blank(string? path) => string.IsNullOrWhiteSpace(path) ? null : path;
}
