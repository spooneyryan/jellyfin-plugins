using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bookmarks.Clips;

/// <summary>
/// Runs ffmpeg for a job with a start and an end line naming the job: its exit code and how long it ran, so an admin can
/// see from the log which clip or export loaded the server and for how long. Ids only, never a path or a name.
/// </summary>
internal static class FfmpegRunLog
{
    /// <summary>The job kind of a clip (<c>{Job:l}</c>), followed by the bookmark's id.</summary>
    public const string Clip = "clip of bookmark";

    /// <summary>The job kind of a playlist export (<c>{Job:l}</c>), followed by the export's id.</summary>
    public const string PlaylistExport = "playlist export";

    /// <summary>
    /// Runs ffmpeg (<see cref="IFfmpegRunner.RunAsync"/>) between an Information line when it starts and one when it ends:
    /// its exit code (0 when it worked, ffmpeg's when it failed, none when it was stopped) and the time it took.
    /// </summary>
    /// <param name="runner">The runner.</param>
    /// <param name="logger">The job's logger.</param>
    /// <param name="job">What the job is (<see cref="Clip"/>, <see cref="PlaylistExport"/>).</param>
    /// <param name="jobId">The bookmark's or the export's id.</param>
    /// <param name="ffmpegPath">The ffmpeg executable.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="expectedDuration">The output's length.</param>
    /// <param name="progress">Receives progress from 0 to 1.</param>
    /// <param name="cancellationToken">Stops ffmpeg.</param>
    /// <returns>A task that completes when ffmpeg exits successfully.</returns>
    public static async Task RunAsync(
        this IFfmpegRunner runner,
        ILogger logger,
        string job,
        Guid jobId,
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        TimeSpan expectedDuration,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(logger);
        logger.LogInformation("ffmpeg started for the {Job:l} {JobId}", job, jobId);
        var started = Stopwatch.GetTimestamp();
        try
        {
            await runner.RunAsync(ffmpegPath, arguments, expectedDuration, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("ffmpeg was stopped for the {Job:l} {JobId} after {Elapsed}", job, jobId, Elapsed(started));
            throw;
        }
        catch (ClipExtractionException ex)
        {
            logger.LogInformation("ffmpeg failed for the {Job:l} {JobId} with exit code {ExitCode} after {Elapsed}", job, jobId, ex.ExitCode, Elapsed(started));
            throw;
        }

        logger.LogInformation("ffmpeg finished the {Job:l} {JobId} with exit code {ExitCode} after {Elapsed}", job, jobId, 0, Elapsed(started));
    }

    // Whole seconds are enough for a job that runs for seconds to hours.
    private static TimeSpan Elapsed(long started)
        => TimeSpan.FromSeconds(Math.Round(Stopwatch.GetElapsedTime(started).TotalSeconds));
}
