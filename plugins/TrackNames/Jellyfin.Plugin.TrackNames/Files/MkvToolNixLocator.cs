using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// Finds MKVToolNix (mkvpropedit and mkvmerge, both needed to write a name into an MKV file): in the folder set in
/// Settings (<c>MkvToolNixFolder</c>) when one is set, and only there; otherwise in the folders it installs itself in:
/// <c>%ProgramFiles%\MKVToolNix</c>, then <c>%ProgramFiles(x86)%\MKVToolNix</c> on Windows, <c>/usr/bin</c>, then
/// <c>/usr/local/bin</c> elsewhere. Its version is <c>mkvpropedit --version</c>, run once per program file (its path,
/// size and last-write time) and kept.
/// </summary>
/// <remarks>
/// The PATH is never searched: a program runs from the folder, and a PATH entry can be any folder a user can write to.
/// Nothing runs a file: <c>--version</c> only. A request waits for the version at most <see cref="VersionWait"/>; a
/// version still running is reported as being checked, and a later request finds it kept.
/// </remarks>
internal sealed partial class MkvToolNixLocator
{
    /// <summary>How long <c>--version</c> may run.</summary>
    public static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a request waits for <c>--version</c> before it says the version is being checked.</summary>
    public static readonly TimeSpan VersionWait = TimeSpan.FromSeconds(2);

    private readonly IPluginConfigurationProvider _configuration;
    private readonly IProbeRunner _runner;
    private readonly ILogger _logger;
    private readonly IReadOnlyList<string> _defaultFolders;
    private readonly TimeSpan _versionWait;
    private readonly object _gate = new();
    private (string Key, Task<(string? Version, string? Problem)> Run)? _version;

    /// <summary>
    /// Initializes a new instance of the <see cref="MkvToolNixLocator"/> class.
    /// </summary>
    /// <param name="configuration">The settings (the folder).</param>
    /// <param name="runner">Runs <c>--version</c>.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="defaultFolders">The folders looked in without a setting, in order; by default
    /// <see cref="DefaultFolders"/>.</param>
    /// <param name="versionWait">How long a request waits for the version; by default <see cref="VersionWait"/>.</param>
    public MkvToolNixLocator(IPluginConfigurationProvider configuration, IProbeRunner runner, ILogger logger, IReadOnlyList<string>? defaultFolders = null, TimeSpan? versionWait = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(logger);
        _configuration = configuration;
        _runner = runner;
        _logger = logger;
        _defaultFolders = defaultFolders ?? DefaultFolders();
        _versionWait = versionWait ?? VersionWait;
    }

    /// <summary>
    /// Gets the folders MKVToolNix installs itself in: <c>%ProgramFiles%\MKVToolNix</c> and
    /// <c>%ProgramFiles(x86)%\MKVToolNix</c> on Windows; <c>/usr/bin</c> and <c>/usr/local/bin</c> elsewhere.
    /// </summary>
    /// <returns>The folders, in order, each once.</returns>
    public static IReadOnlyList<string> DefaultFolders()
    {
        if (!OperatingSystem.IsWindows())
        {
            return ["/usr/bin", "/usr/local/bin"];
        }

        var folders = new List<string>();
        foreach (var variable in new[] { "ProgramFiles", "ProgramFiles(x86)" })
        {
            var root = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root))
            {
                var folder = Path.Combine(root, "MKVToolNix");
                if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                {
                    folders.Add(folder);
                }
            }
        }

        return folders;
    }

    /// <summary>
    /// Finds MKVToolNix now: where, how it was found, and its version.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting for <c>--version</c> (a run that started finishes and is kept).</param>
    /// <returns>What was found.</returns>
    public async Task<MkvToolNixInfo> FindAsync(CancellationToken cancellationToken)
    {
        var set = _configuration.GetConfiguration().MkvToolNixFolder?.Trim();
        var places = !string.IsNullOrEmpty(set)
            ? [(set, MkvToolNixInfo.FromSetting)]
            : _defaultFolders.Select(f => (f, MkvToolNixInfo.FromDefault)).ToList();

        string? partial = null;
        foreach (var (folder, how) in places)
        {
            var propedit = Path.Combine(folder, Program("mkvpropedit"));
            var merge = Path.Combine(folder, Program("mkvmerge"));
            var hasPropedit = File.Exists(propedit);
            var hasMerge = File.Exists(merge);
            if (hasPropedit && hasMerge)
            {
                var run = VersionAsync(propedit);
                try
                {
                    await run.WaitAsync(_versionWait, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return new MkvToolNixInfo(false, folder, how, null, "MKVToolNix's version is being checked; look again in a moment.", Checking: true);
                }

                var (version, problem) = await run.ConfigureAwait(false);
                return new MkvToolNixInfo(version is not null, folder, how, version, problem);
            }

            if (hasPropedit || hasMerge)
            {
                partial ??= folder + " has " + (hasPropedit ? "mkvpropedit but not mkvmerge" : "mkvmerge but not mkvpropedit") + "; both are needed.";
            }
        }

        var missing = !string.IsNullOrEmpty(set)
            ? "MKVToolNix (mkvpropedit and mkvmerge) isn't in the folder set in Settings: " + set + "."
            : "MKVToolNix wasn't found. Install MKVToolNix or set its folder in Settings.";
        return new MkvToolNixInfo(false, null, null, null, partial ?? missing);
    }

    /// <summary>
    /// Reads the version from <c>mkvpropedit --version</c>: "mkvpropedit v96.0 ('It's My Life') 64-bit".
    /// </summary>
    /// <param name="output">The output.</param>
    /// <returns>The version ("96.0"), or null.</returns>
    public static string? ParseVersion(string? output)
    {
        var match = VersionPattern().Match(output ?? string.Empty);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string Program(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    [GeneratedRegex(@"^\s*mkvpropedit\s+v(\d+(?:\.\d+)*)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    // The version of a program file, run once per path, size and last-write time.
    private Task<(string? Version, string? Problem)> VersionAsync(string program)
    {
        var file = new FileInfo(program);
        var key = string.Join('|', program, file.Exists ? file.Length : -1, file.Exists ? file.LastWriteTimeUtc.Ticks : 0);
        lock (_gate)
        {
            if (_version is { } kept && string.Equals(kept.Key, key, StringComparison.Ordinal) && !kept.Run.IsFaulted && !kept.Run.IsCanceled)
            {
                return kept.Run;
            }

            var run = RunVersionAsync(program);
            _version = (key, run);
            return run;
        }
    }

    private async Task<(string? Version, string? Problem)> RunVersionAsync(string program)
    {
        try
        {
            var result = await _runner.RunAsync(program, ["--version"], OperatingSystem.IsWindows() ? null : MkvTools.CLocale, VersionTimeout, CancellationToken.None).ConfigureAwait(false);
            var version = result.ExitCode == 0 ? ParseVersion(result.Output) : null;
            if (version is not null)
            {
                _logger.LogInformation("Track Names found MKVToolNix {Version} at {Program}", version, program);
                return (version, null);
            }

            _logger.LogWarning("Track Names: {Program} --version didn't answer with a version (exit code {ExitCode})", program, result.ExitCode);
            return (null, result.TimedOut
                ? "mkvpropedit didn't answer --version in time."
                : "mkvpropedit didn't answer --version with a version; it may be damaged or not MKVToolNix's.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Track Names couldn't run {Program} --version", program);
            return (null, "mkvpropedit couldn't be run: " + ex.Message);
        }
    }
}
