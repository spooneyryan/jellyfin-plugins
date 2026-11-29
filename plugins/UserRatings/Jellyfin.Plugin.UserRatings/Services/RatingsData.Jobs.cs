using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.UserRatings.Api.Models;
using Jellyfin.Plugin.UserRatings.Configuration;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Import;
using Jellyfin.Plugin.UserRatings.Lifecycle;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Services;

/// <summary>
/// The data jobs: the envelope's export and import, Jellyfin Enhanced's import, the job list, the export files.
/// </summary>
internal sealed partial class RatingsData
{
    /// <summary>
    /// Starts the Jellyfin Enhanced review import as a data job: JE's <c>reviews.json</c> and
    /// settings are read first, so a missing or foreign file is this request's 404 or 400.
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="body">Copies, StoreUnmatched, RecreatePurged and the UserMap; null for the defaults.</param>
    /// <param name="dryRun">Whether nothing is written (true by default).</param>
    /// <param name="ifPlan">The dry run's PlanToken; required for a real run.</param>
    /// <returns>The job.</returns>
    /// <exception cref="PluginException">400 a bad request, no ifPlan, or a file of another shape; 403 an admin without
    /// every library; 404 no JE reviews; 409 another job running.</exception>
    public UserRatingsJobDto StartJellyfinEnhancedImport(Guid? adminId, UserRatingsJeImportRequest? body, bool? dryRun, string? ifPlan)
    {
        RequireAllLibraries(adminId, "A Jellyfin Enhanced import");
        var request = JeImportRequest.Parse(dryRun, body);
        if (!request.DryRun && string.IsNullOrWhiteSpace(ifPlan))
        {
            throw PluginException.Invalid(IfPlanNeededMessage);
        }

        var importer = _jellyfinEnhanced ?? throw PluginException.Unavailable("The Jellyfin Enhanced import isn't available.");
        ThrowIfBusy();
        var (file, settings) = importer.Read();
        return _jobs.Start(
            JellyfinEnhancedImport.JobKind,
            request.DryRun,
            async (job, token) => await importer.ImportAsync(file, settings, request, ifPlan, adminId, job, token).ConfigureAwait(false),
            adminId);
    }

    /// <summary>
    /// Builds the export at once (<c>GET Admin/Export</c>).
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <returns>The envelope.</returns>
    public ExportEnvelope Export(Guid? adminId)
    {
        RequireAllLibraries(adminId, "An export");
        var (envelope, counts) = _envelope.Export();
        LogExport("Export", adminId, counts);
        return envelope;
    }

    /// <summary>
    /// Starts the export as a job (<c>POST Admin/Export</c>): its file waits in <c>tmp/</c> for <c>GET Admin/Jobs/{id}/File</c>.
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <returns>The job.</returns>
    public UserRatingsJobDto StartExport(Guid? adminId)
    {
        RequireAllLibraries(adminId, "An export");
        return _jobs.Start(AdminJobRunner.ExportKind, dryRun: true, ExportAsync, adminId);

        async Task<object?> ExportAsync(AdminJob job, CancellationToken cancellationToken)
        {
            job.Progress("Read", 0, 0);
            var (envelope, counts) = _envelope.Export();
            LogExport("Export job " + job.Id.ToString("N", CultureInfo.InvariantCulture), adminId, counts);
            cancellationToken.ThrowIfCancellationRequested();
            var file = Path.Combine(TempDirectory(), "userratings-export-" + job.Id.ToString("N", CultureInfo.InvariantCulture) + ".json");
            job.File = file;
            var stream = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
            await using (stream.ConfigureAwait(false))
            {
                // The kit's shape, as GET Export writes it (ToUtf8Bytes): the users' ids in the "N" format, Deleted only when true.
                await JsonSerializer.SerializeAsync(stream, envelope.ToJson(), JsonStoreFormat.Options, cancellationToken).ConfigureAwait(false);
            }

            counts["FileName"] = DownloadName(envelope.ExportedUtc);
            return counts;
        }
    }

    /// <summary>
    /// Gets a finished export job's file.
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="jobId">The job.</param>
    /// <returns>The file and the name to save it under.</returns>
    public (string Path, string Name) ExportFile(Guid? adminId, Guid jobId)
    {
        RequireAllLibraries(adminId, "An export");
        var path = _jobs.FileOf(jobId);

        // The name the job reported, from the export's ExportedUtc (as GET Export's), not the file's time.
        var name = _jobs.Get(jobId).Report is IDictionary<string, object?> report && report.TryGetValue("FileName", out var reported) && reported is string text
            ? text
            : DownloadName(File.GetLastWriteTimeUtc(path));
        return (path, name);
    }

    /// <summary>
    /// Stores an import's body in <c>tmp/</c> and starts the import job (<c>POST Admin/Import</c>).
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="body">The request body.</param>
    /// <param name="length">The declared length, if any.</param>
    /// <param name="mode">Merge or Replace.</param>
    /// <param name="dryRun">Whether it writes nothing; true by default.</param>
    /// <param name="mapUsersBy">Id or Name.</param>
    /// <param name="ifPlan">The dry run's PlanToken, for a real run.</param>
    /// <param name="cancellationToken">Cancels the upload.</param>
    /// <returns>The job.</returns>
    public async Task<UserRatingsJobDto> StartImportAsync(Guid? adminId, Stream body, long? length, string? mode, bool? dryRun, string? mapUsersBy, string? ifPlan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        RequireAllLibraries(adminId, "An import");
        var request = ImportRequest.Parse(mode, dryRun, mapUsersBy);
        if (!request.DryRun && string.IsNullOrWhiteSpace(ifPlan))
        {
            throw PluginException.Invalid(IfPlanNeededMessage);
        }

        ThrowIfBusy();
        if (length > ExportEnvelope.MaxImportBytes)
        {
            throw TooLarge();
        }

        var file = Path.Combine(TempDirectory(), "userratings-import-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".json");
        var hold = _jobs.HoldUpload(file);
        try
        {
            var target = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using (target.ConfigureAwait(false))
            {
                // Counted exactly while it is copied; Kestrel stopping the read at the route's [RequestSizeLimit] is
                // the same 413 and code, so the Data tab says why, not a network error.
                await RequestBody.CopyToAsync(body, length, target, ExportEnvelope.MaxImportBytes, cancellationToken, TooLargeMessage, TooLargeCode).ConfigureAwait(false);
            }

            return _jobs.Start(
                AdminJobRunner.ImportKind,
                request.DryRun,
                async (job, token) =>
                {
                    try
                    {
                        return await _envelope.ImportAsync(file, request, ifPlan, adminId, job, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        TryDelete(file);
                        hold.Dispose();
                    }
                },
                adminId);
        }
        catch
        {
            TryDelete(file);
            hold.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Deletes the data jobs' files in <c>tmp/</c> that nothing holds: an export's file past
    /// its hour, and what a kill left, an export's file or an upload cut short. Run at the start and as the daily
    /// maintenance's <see cref="TempStep"/>.
    /// </summary>
    /// <returns>The step's report: the files deleted.</returns>
    public IDictionary<string, object?> SweepTemp()
    {
        var deleted = _jobs.SweepTemp(Path.Combine(_store.DataDirectory, TempFolder));
        if (deleted > 0)
        {
            _logger.LogInformation("Deleted {Count} data job file(s) from tmp/", deleted);
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal) { ["Deleted"] = deleted };
    }

    /// <summary>Lists the jobs.</summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <returns>The running one and the last finished ones.</returns>
    public IReadOnlyList<UserRatingsJobDto> Jobs(Guid? adminId)
    {
        RequireAllLibraries(adminId, "A data job");
        return _jobs.List();
    }

    /// <summary>Gets a job.</summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="jobId">Its id.</param>
    /// <returns>The job.</returns>
    public UserRatingsJobDto Job(Guid? adminId, Guid jobId)
    {
        RequireAllLibraries(adminId, "A data job");
        return _jobs.Get(jobId);
    }

    /// <summary>Cancels a job before its write phase, or deletes a finished export's file.</summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="jobId">Its id.</param>
    /// <returns>False when the export's file is withdrawn but still open, so its delete waits (<see cref="AdminJobRunner.Cancel"/>).</returns>
    public bool CancelJob(Guid? adminId, Guid jobId)
    {
        RequireAllLibraries(adminId, "A data job");
        _logger.LogInformation("Data job {JobId}: cancel or file delete asked by {Actor}", jobId, AdminActor.Of(adminId));
        return _jobs.Cancel(jobId);
    }

    private static string DownloadName(DateTime utc) => ExportFileStem + "-export-" + utc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".json";

    // An export copies every member's ratings and reviews out of the server: the log says who and how many, never a text.
    private void LogExport(string what, Guid? adminId, IDictionary<string, object?> counts)
        => _logger.LogInformation(
            "{What} by {Actor}: {Ratings} ratings, {Reviews} reviews, {Archived} archived",
            what,
            AdminActor.Of(adminId),
            counts.TryGetValue("Ratings", out var ratings) ? ratings : 0,
            counts.TryGetValue("Reviews", out var reviews) ? reviews : 0,
            counts.TryGetValue("Archived", out var archived) ? archived : 0);
}
