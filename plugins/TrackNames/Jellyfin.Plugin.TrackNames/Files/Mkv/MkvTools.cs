using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Candidates;

namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// The programs the MKV writer runs, each as a child process with its arguments through <c>ArgumentList</c>
/// (<see cref="IProbeRunner"/>): <c>mkvmerge -J</c> (the tracks), mkvpropedit (the write) from MKVToolNix's folder, and
/// Jellyfin's ffprobe (what Jellyfin will read).
/// </summary>
internal sealed class MkvTools
{
    /// <summary>How long <c>mkvmerge -J</c> and ffprobe may run.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How long mkvpropedit may run before it is killed (and the backup restored).</summary>
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The environment MKVToolNix's programs run with outside Windows (see <see cref="Environment"/>).</summary>
    internal static readonly IReadOnlyDictionary<string, string> CLocale = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["LC_ALL"] = "C.UTF-8",
        ["LANG"] = "C.UTF-8"
    };

    private readonly IProbeRunner _runner;
    private readonly Func<string?> _ffprobe;
    private readonly bool _windows;

    /// <summary>
    /// Initializes a new instance of the <see cref="MkvTools"/> class.
    /// </summary>
    /// <param name="runner">Runs the programs.</param>
    /// <param name="ffprobe">Gets Jellyfin's ffprobe (<c>IMediaEncoder.ProbePath</c>).</param>
    /// <param name="windows">Whether the tools are Windows' (by default, whether this is Windows); see
    /// <see cref="Environment"/>.</param>
    public MkvTools(IProbeRunner runner, Func<string?> ffprobe, bool? windows = null)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(ffprobe);
        _runner = runner;
        _ffprobe = ffprobe;
        _windows = windows ?? OperatingSystem.IsWindows();
    }

    /// <summary>
    /// Gets the environment mkvmerge and mkvpropedit run with: none on Windows, where <c>--ui-language en</c> makes their
    /// messages English; elsewhere <c>LC_ALL</c> and <c>LANG</c> set to <c>C.UTF-8</c> instead, since there
    /// <c>--ui-language</c> wants a locale installed by its full name and fails without it. UTF-8 keeps the names'
    /// characters (and the paths') as they are.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Environment => _windows ? null : CLocale;

    /// <summary>Gets or sets how long mkvpropedit may run; a test's shorter one kills it mid-write.</summary>
    public TimeSpan WriteTimeLimit { get; set; } = WriteTimeout;

    /// <summary>
    /// Gets the program's file in MKVToolNix's folder.
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <param name="name">The program (<c>mkvmerge</c>, <c>mkvpropedit</c>).</param>
    /// <returns>Its path.</returns>
    public static string Program(string folder, string name) => Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".exe" : name);

    /// <summary>
    /// Reads a file's tracks with <c>mkvmerge -J</c>.
    /// </summary>
    /// <param name="folder">MKVToolNix's folder.</param>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Kills it and throws.</param>
    /// <returns>The tracks; null when mkvmerge gave no JSON (with why).</returns>
    public async Task<(MkvTrackList? Tracks, string? Problem)> IdentifyAsync(string folder, string path, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> arguments = _windows ? ["--ui-language", "en", "-J", path] : ["-J", path];
        var run = await _runner.RunAsync(Program(folder, "mkvmerge"), arguments, Environment, ReadTimeout, cancellationToken).ConfigureAwait(false);
        var tracks = MkvTrackList.Parse(run.Output);
        if (tracks is not null)
        {
            return (tracks, null);
        }

        return (null, run.TimedOut
            ? "mkvmerge didn't answer in time."
            : "mkvmerge couldn't read the file (exit code " + run.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + (string.IsNullOrEmpty(run.Error) ? ")." : "): " + run.Error));
    }

    /// <summary>
    /// Reads a file's streams with Jellyfin's ffprobe.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Kills it and throws.</param>
    /// <returns>The streams; null when ffprobe isn't there or gave no JSON (with why).</returns>
    public async Task<(ProbedStreams? Streams, string? Problem)> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        var ffprobe = _ffprobe();
        if (string.IsNullOrWhiteSpace(ffprobe))
        {
            return (null, "Jellyfin's ffprobe isn't known.");
        }

        var run = await _runner.RunAsync(ffprobe, ProbedStreams.Arguments(path), ReadTimeout, cancellationToken).ConfigureAwait(false);
        var streams = run.ExitCode == 0 ? ProbedStreams.Parse(run.Output) : null;
        return streams is not null
            ? (streams, null)
            : (null, run.TimedOut ? "ffprobe didn't answer in time." : "ffprobe couldn't read the file" + (string.IsNullOrEmpty(run.Error) ? "." : ": " + run.Error));
    }

    /// <summary>
    /// Runs mkvpropedit with some tracks' changes. Only the exit code counts (it prints "The changes are
    /// written to the file." before some errors): 0 is success, 1 warnings (written; the check decides), 2 an error with
    /// the file unchanged. Never cancelled by a request: a write runs to its end or its time limit.
    /// </summary>
    /// <param name="folder">MKVToolNix's folder.</param>
    /// <param name="path">The file.</param>
    /// <param name="edits">The changes.</param>
    /// <returns>The exit code, whether it was killed for its time, and its error lines.</returns>
    public async Task<(int ExitCode, bool TimedOut, string? Errors)> EditAsync(string folder, string path, IReadOnlyList<MkvEdit> edits)
    {
        var run = await _runner.RunAsync(Program(folder, "mkvpropedit"), MkvEdit.Arguments(path, edits, uiLanguage: _windows), Environment, WriteTimeLimit, CancellationToken.None).ConfigureAwait(false);
        return (run.ExitCode, run.TimedOut, Errors(run.Output) ?? (string.IsNullOrWhiteSpace(run.Error) ? null : run.Error));
    }

    /// <summary>
    /// Gets mkvpropedit's error and warning lines from its <c>--gui-mode</c> output (<c>#GUI#error</c>,
    /// <c>#GUI#warning</c>), joined; null for none.
    /// </summary>
    /// <param name="output">The output.</param>
    /// <returns>The lines, or null.</returns>
    public static string? Errors(string? output)
    {
        var lines = (output ?? string.Empty)
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.StartsWith("#GUI#error", StringComparison.Ordinal) || l.StartsWith("#GUI#warning", StringComparison.Ordinal)
                || l.StartsWith("Error:", StringComparison.Ordinal) || l.StartsWith("Warning:", StringComparison.Ordinal))
            .Select(l => l.Replace("#GUI#error ", string.Empty, StringComparison.Ordinal).Replace("#GUI#warning ", string.Empty, StringComparison.Ordinal))
            .ToList();
        return lines.Count == 0 ? null : string.Join(" ", lines);
    }
}
