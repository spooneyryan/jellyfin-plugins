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
/// Reads the commentary and visually-impaired flags of a file's own audio tracks with Jellyfin's ffprobe: Jellyfin
/// doesn't store them (12.4 reads the default, forced, hearing-impaired and original flags only). It only reads the file.
/// </summary>
/// <remarks>
/// <para>The command is <c>ffprobe -v error -hide_banner -select_streams a -show_entries
/// stream=index:stream_disposition=comment,visual_impaired -of json -i &lt;file&gt;</c>, started without a shell
/// (<c>ArgumentList</c>), below normal priority. ffprobe lists the file's audio streams in the file's order, so the n-th
/// is the track at audio position n.</para>
/// <para>At most <see cref="MaxConcurrent"/> run at once; one that runs longer than <see cref="Timeout"/> is killed. A file
/// whose audio count differs from Jellyfin's (changed since Jellyfin last read it) gives no flags
/// (<see cref="ProbeOutcomes.Mismatch"/>). Only a full path on a local drive to a file that exists is probed: no URL, no
/// device path, and in this version no network share (<c>\\server\share</c>) or mapped network drive
/// (<see cref="ProbeOutcomes.NotLocal"/>), which is told from the path and the drive's type alone, before anything looks
/// at the file, so a share that doesn't answer never holds the scan up. On Linux and macOS every full path counts as
/// local.</para>
/// </remarks>
internal sealed class DispositionProbe : IDispositionProbe, IDisposable
{
    /// <summary>How many probes run at once.</summary>
    public const int MaxConcurrent = 2;

    /// <summary>The longest output read: 1 MB (a file with thousands of audio streams would be far less).</summary>
    public const int MaxOutputChars = 1024 * 1024;

    private readonly Func<string?> _probePath;
    private readonly IProbeRunner _runner;
    private readonly ILogger _logger;
    private readonly Func<string, DriveType> _driveType;
    private readonly SemaphoreSlim _slots = new(MaxConcurrent, MaxConcurrent);

    /// <summary>
    /// Initializes a new instance of the <see cref="DispositionProbe"/> class.
    /// </summary>
    /// <param name="probePath">Jellyfin's ffprobe (<c>IMediaEncoder.ProbePath</c>), read at every probe.</param>
    /// <param name="runner">Runs ffprobe.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="driveType">Gets a drive's type from its root (<c>C:\</c>); by default Windows' answer.</param>
    public DispositionProbe(Func<string?> probePath, IProbeRunner runner, ILogger logger, Func<string, DriveType>? driveType = null)
    {
        ArgumentNullException.ThrowIfNull(probePath);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(logger);
        _probePath = probePath;
        _runner = runner;
        _logger = logger;
        _driveType = driveType ?? DriveTypeOf;
    }

    /// <summary>Gets how long one probe may run: 30 seconds.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets ffprobe's arguments for a file.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Arguments(string path)
        => ["-v", "error", "-hide_banner", "-select_streams", "a", "-show_entries", "stream=index:stream_disposition=comment,visual_impaired", "-of", "json", "-i", path];

    /// <summary>
    /// Gets whether a path may be probed at all: a full path, not a URL or a device path (<see cref="IsNetworkPath"/>
    /// tells the network paths apart).
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>Whether it may.</returns>
    public static bool IsProbeablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains("://", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        var normalized = path.Replace('/', '\\');
        return !normalized.StartsWith(@"\\?\", StringComparison.Ordinal)
            && !normalized.StartsWith(@"\\.\", StringComparison.Ordinal)
            && !normalized.StartsWith(@"\??\", StringComparison.Ordinal);
    }

    /// <summary>
    /// Gets whether a full path is on the network: a share (<c>\\server\share</c>, <c>//server/share</c>) or, on
    /// Windows, a drive whose type is <see cref="DriveType.Network"/>. Nothing reads the path itself.
    /// </summary>
    /// <param name="path">The path, fully qualified.</param>
    /// <param name="driveType">Gets a drive's type from its root.</param>
    /// <returns>Whether it is on the network.</returns>
    public static bool IsNetworkPath(string path, Func<string, DriveType> driveType)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(driveType);
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
            || path.StartsWith(@"\/", StringComparison.Ordinal) || path.StartsWith(@"/\", StringComparison.Ordinal))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows() || path.Length < 2 || path[1] != ':' || !char.IsAsciiLetter(path[0]))
        {
            return false;
        }

        return driveType(char.ToUpperInvariant(path[0]) + @":\") == DriveType.Network;
    }

    /// <summary>
    /// Reads ffprobe's JSON.
    /// </summary>
    /// <param name="json">The output.</param>
    /// <param name="expectedAudioTracks">How many audio tracks of its own Jellyfin says the file has.</param>
    /// <returns>The result: the flags, or why there are none.</returns>
    public static ProbeResult Parse(string json, int expectedAudioTracks)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            if (!document.RootElement.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
            {
                return expectedAudioTracks == 0
                    ? new ProbeResult(ProbeOutcomes.Ok, FileFlags.None, null)
                    : new ProbeResult(ProbeOutcomes.Mismatch, null, "ffprobe listed no audio track.");
            }

            var comment = new List<int>();
            var visualImpaired = new List<int>();
            var position = 0;
            foreach (var stream in streams.EnumerateArray())
            {
                position++;
                if (stream.TryGetProperty("disposition", out var disposition) && disposition.ValueKind == JsonValueKind.Object)
                {
                    if (IsSet(disposition, "comment"))
                    {
                        comment.Add(position);
                    }

                    if (IsSet(disposition, "visual_impaired"))
                    {
                        visualImpaired.Add(position);
                    }
                }
            }

            return position != expectedAudioTracks
                ? new ProbeResult(ProbeOutcomes.Mismatch, null, $"ffprobe found {position} audio tracks, Jellyfin {expectedAudioTracks}.")
                : new ProbeResult(ProbeOutcomes.Ok, new FileFlags(comment, visualImpaired), null);
        }
        catch (JsonException)
        {
            return new ProbeResult(ProbeOutcomes.Failed, null, "ffprobe's output wasn't JSON.");
        }
    }

    /// <inheritdoc />
    public async Task<ProbeResult> ProbeAsync(string? path, int expectedAudioTracks, CancellationToken cancellationToken)
    {
        if (!IsProbeablePath(path))
        {
            return new ProbeResult(ProbeOutcomes.NotAFile, null, "The path isn't a full path to a local file.");
        }

        if (IsNetworkPath(path!, _driveType))
        {
            return new ProbeResult(ProbeOutcomes.NotLocal, null, "The file is on a network share or drive; only local drives are probed in this version.");
        }

        if (!File.Exists(path))
        {
            return new ProbeResult(ProbeOutcomes.NotAFile, null, "The file isn't there.");
        }

        var ffprobe = _probePath();
        if (string.IsNullOrWhiteSpace(ffprobe) || !File.Exists(ffprobe))
        {
            return new ProbeResult(ProbeOutcomes.NoProbe, null, "Jellyfin's ffprobe wasn't found.");
        }

        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = await _runner.RunAsync(ffprobe, Arguments(path!), Timeout, cancellationToken).ConfigureAwait(false);
            if (run.TimedOut)
            {
                _logger.LogWarning("ffprobe took longer than {Seconds} s on a file and was stopped; its flags are unknown this time", Timeout.TotalSeconds);
                return new ProbeResult(ProbeOutcomes.TimedOut, null, "ffprobe took too long.");
            }

            if (run.ExitCode != 0)
            {
                _logger.LogDebug("ffprobe failed with exit code {ExitCode}: {Error}", run.ExitCode, run.Error);
                return new ProbeResult(ProbeOutcomes.Failed, null, $"ffprobe failed with exit code {run.ExitCode}.");
            }

            return Parse(run.Output, expectedAudioTracks);
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _slots.Dispose();

    private static DriveType DriveTypeOf(string root)
    {
        try
        {
            return new DriveInfo(root).DriveType;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return DriveType.Unknown;
        }
    }

    private static bool IsSet(JsonElement disposition, string name)
        => disposition.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number != 0;
}
