using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Jobs;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TrackNames.Api;

/// <summary>
/// The file jobs, for administrators: each write of names into a file (and each undo of one), its state while it runs
/// and how it ended, and the two ways to settle a job that needs attention. Jobs are started by saving names with the
/// <c>file</c> target and by History's Undo.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("TrackNames/Jobs")]
[Produces(MediaTypeNames.Application.Json)]
[KitAbiGate]
[PluginExceptionFilter]
public class TrackNamesJobsController : ControllerBase
{
    private readonly ITrackNamesFileJobs _jobs;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackNamesJobsController"/> class.
    /// </summary>
    /// <param name="jobs">The file jobs.</param>
    public TrackNamesJobsController(ITrackNamesFileJobs jobs)
    {
        _jobs = jobs;
    }

    /// <summary>
    /// Gets the file jobs, the newest first (an ended job is kept 30 days).
    /// </summary>
    /// <param name="itemId">Only this item's jobs (one version), when given.</param>
    /// <response code="200">The jobs.</response>
    /// <returns>The list.</returns>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<TrackNamesFileJobDto>> GetTrackNamesJobs([FromQuery] Guid? itemId)
        => Ok(_jobs.List(itemId));

    /// <summary>
    /// Gets a file job: where it is (<c>State</c>), and how it ended (<c>Outcome</c>, <c>Message</c>, <c>Refusals</c>).
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <response code="200">The job.</response>
    /// <response code="404">There is no such job.</response>
    /// <returns>The job's state.</returns>
    [HttpGet("{jobId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<TrackNamesFileJobDto> GetTrackNamesJob([FromRoute, Required] Guid jobId)
        => Ok(_jobs.Get(jobId));

    /// <summary>
    /// Tries the restore of a job that needs attention again: the backup taken before its write is written back, when
    /// the file's video and audio data are still the ones backed up. Recorded in the history.
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <response code="200">Tried; the job: ended <c>Restored</c>, or still needing attention with the new
    /// reason.</response>
    /// <response code="404">There is no such job.</response>
    /// <response code="409">There is nothing to put back; <c>code</c> says why (<c>NotNeedsAttention</c>,
    /// <c>NamesInFile</c>: the write checked out and is never put back, <c>NoBackup</c>).</response>
    /// <returns>The job.</returns>
    [HttpPost("{jobId}/Restore")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TrackNamesFileJobDto>> RestoreTrackNamesJob([FromRoute, Required] Guid jobId, CancellationToken cancellationToken)
        => Ok(await _jobs.RetryRestoreAsync(jobId, User.IsApiKey() ? null : User.GetUserId(), cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Finishes a job that needs attention because its write checked out but couldn't be recorded: the write is
    /// recorded and shown in Jellyfin, and the leftover backup deleted (never put back).
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <response code="200">Tried; the job: ended, or still needing attention with the new reason.</response>
    /// <response code="404">There is no such job.</response>
    /// <response code="409">There is no write to record; <c>code</c> says why (<c>NotNeedsAttention</c>,
    /// <c>NotWritten</c>).</response>
    /// <returns>The job.</returns>
    [HttpPost("{jobId}/Finish")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TrackNamesFileJobDto>> FinishTrackNamesJob([FromRoute, Required] Guid jobId, CancellationToken cancellationToken)
        => Ok(await _jobs.FinishRecordingAsync(jobId, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Settles a job that needs attention by keeping the file as it is now: a write that checked out is recorded as
    /// written; otherwise the backup taken before the write is discarded. Recorded in the history.
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <response code="200">Settled; the job, ended (<c>BackupDiscarded</c>, or a write's outcome).</response>
    /// <response code="404">There is no such job.</response>
    /// <response code="409">The job doesn't need attention (<c>NotNeedsAttention</c>).</response>
    /// <returns>The job.</returns>
    [HttpPost("{jobId}/Keep")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TrackNamesFileJobDto>> KeepTrackNamesJobFile([FromRoute, Required] Guid jobId, CancellationToken cancellationToken)
        => Ok(await _jobs.KeepFileAsync(jobId, User.IsApiKey() ? null : User.GetUserId(), cancellationToken).ConfigureAwait(false));
}
