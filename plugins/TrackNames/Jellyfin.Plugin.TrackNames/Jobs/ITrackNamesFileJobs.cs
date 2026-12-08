using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Api.Models;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// The file jobs, behind <c>/TrackNames/Jobs</c>: a job's state, an item's jobs, and settling a job that needs
/// attention.
/// </summary>
public interface ITrackNamesFileJobs
{
    /// <summary>
    /// Gets a job.
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <returns>The job.</returns>
    /// <exception cref="Kit.Api.PluginException">404 when there is no such job.</exception>
    TrackNamesFileJobDto Get(Guid jobId);

    /// <summary>
    /// Gets the jobs, newest first: an item's, or all.
    /// </summary>
    /// <param name="itemId">The item; null for all.</param>
    /// <returns>The jobs.</returns>
    IReadOnlyList<TrackNamesFileJobDto> List(Guid? itemId);

    /// <summary>
    /// Tries the restore of a job that needs attention again: its backup is written back when the file's video and audio
    /// data are still the ones backed up. Recorded in the history.
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="by">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting (for a running job).</param>
    /// <returns>The job: ended <c>Restored</c>, or still needing attention with the new reason.</returns>
    /// <exception cref="Kit.Api.PluginException">404 when there is no such job; 409 (<c>NotNeedsAttention</c>,
    /// <c>NamesInFile</c>, <c>NoBackup</c>) when there is nothing to put back.</exception>
    Task<TrackNamesFileJobDto> RetryRestoreAsync(Guid jobId, Guid? by, CancellationToken cancellationToken);

    /// <summary>
    /// Finishes a job that needs attention because its write checked out but couldn't be recorded: the write recorded
    /// and shown in Jellyfin (or, the file changed since, recorded only), the leftover backup deleted.
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="cancellationToken">Stops waiting (for a running job).</param>
    /// <returns>The job: ended, or still needing attention with the new reason.</returns>
    /// <exception cref="Kit.Api.PluginException">404 when there is no such job; 409 (<c>NotNeedsAttention</c>,
    /// <c>NotWritten</c>) when there is no write to record.</exception>
    Task<TrackNamesFileJobDto> FinishRecordingAsync(Guid jobId, CancellationToken cancellationToken);

    /// <summary>
    /// Settles a job that needs attention by keeping the file as it is now: a write that checked out is recorded as
    /// written; otherwise the backup is discarded. Recorded in the history.
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="by">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting (for a running job).</param>
    /// <returns>The job, ended (<c>BackupDiscarded</c>, or a write's outcome).</returns>
    /// <exception cref="Kit.Api.PluginException">404 when there is no such job; 409 (<c>NotNeedsAttention</c>) when it
    /// doesn't need attention.</exception>
    Task<TrackNamesFileJobDto> KeepFileAsync(Guid jobId, Guid? by, CancellationToken cancellationToken);
}
