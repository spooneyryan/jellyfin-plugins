using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// The file jobs for the API: starts a write of names into an item's file (the <c>file</c> target), an undo of one
/// (History's Undo), and answers a job's state. Everything a job checks is checked again when it runs; what is checked
/// here is what makes the request itself wrong now (409).
/// </summary>
internal sealed class FileJobsService : ITrackNamesFileJobs
{
    /// <summary>The kind whose write sets the commentary flag (with the setting on).</summary>
    public const string CommentaryKind = "commentary";

    /// <summary>The refusal's code when a job asked to be settled doesn't need attention.</summary>
    public const string NotNeedsAttention = "NotNeedsAttention";

    /// <summary>The refusal's code when a job's restore is asked for and it keeps no backup.</summary>
    public const string NoBackup = "NoBackup";

    /// <summary>The refusal's code when a job's restore is asked for and its write checked out: it is never put
    /// back.</summary>
    public const string NamesInFile = "NamesInFile";

    /// <summary>The refusal's code when a job's recording is asked for and its write never checked out.</summary>
    public const string NotWritten = "NotWritten";

    private readonly FileJobRunner _runner;
    private readonly FileWriteCheck _check;
    private readonly MkvToolNixLocator _mkvToolNix;
    private readonly OverrideStore _store;
    private readonly StreamRows _rows;
    private readonly IPluginConfigurationProvider _configuration;
    private readonly Func<ILibraryManager?> _library;
    private readonly TimeProvider _time;
    private readonly Lock _enqueue = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="FileJobsService"/> class.
    /// </summary>
    /// <param name="runner">The runner.</param>
    /// <param name="check">The guards.</param>
    /// <param name="mkvToolNix">Finds MKVToolNix, for Diagnostics.</param>
    /// <param name="store">The names kept in Jellyfin.</param>
    /// <param name="rows">Jellyfin's stored streams.</param>
    /// <param name="configuration">The settings (<c>SetCommentaryFlag</c>).</param>
    /// <param name="library">Gets Jellyfin's library.</param>
    /// <param name="time">The clock; by default the system's.</param>
    public FileJobsService(
        FileJobRunner runner,
        FileWriteCheck check,
        MkvToolNixLocator mkvToolNix,
        OverrideStore store,
        StreamRows rows,
        IPluginConfigurationProvider configuration,
        Func<ILibraryManager?> library,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(mkvToolNix);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(library);
        _runner = runner;
        _check = check;
        _mkvToolNix = mkvToolNix;
        _store = store;
        _rows = rows;
        _configuration = configuration;
        _library = library;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Gets the runner.</summary>
    public FileJobRunner Runner => _runner;

    /// <summary>
    /// Refuses (409 <c>JobRunning</c>) any change of an item's names while a write into its file is queued or running.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <exception cref="PluginException">409 when one is.</exception>
    public void ThrowIfBusy(Guid itemId)
    {
        if (_runner.ActiveFor(itemId) is not null)
        {
            throw Conflict(FileRefusals.JobRunning, "A write into this item's file is queued or running; wait for it to end, then try again.");
        }
    }

    /// <summary>
    /// Refuses (409 <c>NeedsAttention</c>) a write into a file while an earlier write's backup is kept for it.
    /// </summary>
    /// <param name="video">The item (one version).</param>
    /// <exception cref="PluginException">409 when it is.</exception>
    public void ThrowIfBackupKept(Video video)
    {
        ArgumentNullException.ThrowIfNull(video);
        if (_runner.HoldingBackupFor(video.Path) is not null)
        {
            throw Conflict(FileRefusals.NeedsAttention, FileJobRunner.NeedsAttentionText);
        }
    }

    /// <summary>
    /// Gets the refusal for a file whose earlier write keeps its backup, for the dialog's file-write check.
    /// </summary>
    /// <param name="video">The item (one version).</param>
    /// <returns>The refusal, or null.</returns>
    public TrackNamesFileRefusalDto? BackupKeptRefusal(Video video)
        => video is not null && _runner.HoldingBackupFor(video.Path) is not null
            ? new TrackNamesFileRefusalDto { Code = FileRefusals.NeedsAttention, Text = FileJobRunner.NeedsAttentionText }
            : null;

    /// <summary>
    /// Checks that a write into a video's file can start now: no job of the item's running, no earlier write's backup
    /// kept for the file, an MKV, MP4 or M4V file, and every guard clear (for an MP4, the free space for its copy).
    /// </summary>
    /// <param name="video">The item (one version).</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>A task.</returns>
    /// <exception cref="PluginException">409 with the refusal's code when it can't.</exception>
    public async Task CheckStartAsync(Video video, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(video);
        ThrowIfBusy(video.Id);
        ThrowIfBackupKept(video);
        var guards = await _check.CheckAsync(video, cancellationToken).ConfigureAwait(false);
        if (!guards.Available)
        {
            var first = guards.Refusals.Count > 0 ? guards.Refusals[0] : null;
            throw Conflict(first?.Code ?? FileRefusals.CheckFailed, string.Join(" ", guards.Refusals.Select(r => r.Text)));
        }
    }

    /// <summary>
    /// Queues a write of names into a video's file. With the setting <c>SetCommentaryFlag</c> on, the commentary flag is
    /// set for the <c>commentary</c> kind and cleared for any other kind (a track that isn't a commentary any more); a
    /// change without a kind leaves the flag as it is. The item is checked for a running job again under the same lock
    /// as the queueing, so two requests can't both queue a write.
    /// </summary>
    /// <param name="video">The item (one version), checked by <see cref="CheckStartAsync"/>.</param>
    /// <param name="changes">The names, checked; one per position.</param>
    /// <param name="requestedBy">The administrator; null for an API key.</param>
    /// <returns>The job.</returns>
    /// <exception cref="PluginException">409 when a job of the item's is queued or running already.</exception>
    public FileJob StartWrite(Video video, IReadOnlyList<TrackNameChange> changes, Guid? requestedBy)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(changes);
        var tracks = ReadTracks(video);
        var flag = _configuration.GetConfiguration().SetCommentaryFlag;
        var job = new FileJob
        {
            Id = Guid.NewGuid(),
            Kind = FileJob.KindWrite,
            ItemId = video.Id,
            ItemName = VersionNames.ItemName(video),
            Path = video.Path,
            Container = FileContainers.Classify(video.Path, video.Container),
            RequestedBy = requestedBy,
            CreatedUtc = _time.GetUtcNow().UtcDateTime,
            Tracks = changes.Select(c => new FileJobTrack
            {
                AudioPosition = c.AudioPosition,
                Name = c.Name,
                Kind = c.Kind,
                Flag = FlagFor(flag, c.Kind),
                ShownBefore = c.AudioPosition <= tracks.Tracks.Count ? tracks.Tracks[c.AudioPosition - 1].StoredTitle : null
            }).ToList()
        };
        return Enqueue(job);
    }

    /// <summary>
    /// Undoes a write into a file (History's Undo): writes the old name back and puts the commentary flag back as it was
    /// (removed when the file had none), as a job, and waits for the job to end (Jellyfin's records then show the old
    /// name).
    /// </summary>
    /// <param name="entry">The write's entry.</param>
    /// <param name="undoneBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting (the job runs on).</param>
    /// <returns>The undo's entry, recorded.</returns>
    /// <exception cref="PluginException">409 with a code when the file or the track changed since, a guard says no, or
    /// the write didn't check out.</exception>
    public async Task<HistoryEntry> UndoAsync(HistoryEntry entry, Guid? undoneBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var write = entry.FileWrite ?? throw Conflict(UndoRefusals.FileNotAvailable, "The entry doesn't say what was written into the file, so it can't be undone.");
        if (entry.AudioPosition is not { } position)
        {
            throw Conflict(UndoRefusals.FileNotAvailable, "The entry doesn't say which track was written.");
        }

        if (_library()?.GetItemById(entry.ItemId) is not Video video)
        {
            throw Conflict(UndoRefusals.NotInLibrary, "The item is no longer in the library.");
        }

        var kept = _store.Find(video.Id)?.Track(position)?.Name;
        if (!FileJobRunner.SameName(kept, entry.After?.Name))
        {
            throw Conflict(UndoRefusals.RenamedSince, "The track was renamed in Jellyfin since; undo that first.");
        }

        await CheckStartAsync(video, cancellationToken).ConfigureAwait(false);
        var tracks = ReadTracks(video);
        var job = Enqueue(new FileJob
        {
            Id = Guid.NewGuid(),
            Kind = FileJob.KindUndo,
            ItemId = video.Id,
            ItemName = VersionNames.ItemName(video),
            Path = video.Path,
            Container = FileContainers.Classify(video.Path, video.Container),
            RequestedBy = undoneBy,
            CreatedUtc = _time.GetUtcNow().UtcDateTime,
            UndoOf = entry.Id,
            Tracks =
            [
                new FileJobTrack
                {
                    AudioPosition = position,
                    Name = write.OldFileName,
                    Kind = null,
                    Flag = MkvEdit.Between(write.FlagAfter, write.FlagBefore),
                    ExpectedName = write.NewFileName,
                    Uid = write.Uid,
                    KeptAfter = entry.After?.Name,
                    Keep = entry.Before,
                    ShownBefore = position <= tracks.Tracks.Count ? tracks.Tracks[position - 1].StoredTitle : null
                }
            ]
        });

        // To its end: Jellyfin's records have the old name again when the undo answers.
        var ended = await _runner.WaitAsync(job.Id, j => j.IsFinished, cancellationToken).ConfigureAwait(false);
        if (ended.Outcome is FileJobOutcomes.Written or FileJobOutcomes.WrittenNotShownYet)
        {
            return History(ended) ?? throw Conflict(UndoRefusals.FileNotAvailable, "The old name is in the file again, but the undo couldn't be recorded.");
        }

        var refusal = ended.Refusals.Count > 0 ? ended.Refusals[0] : null;
        throw Conflict(refusal?.Code ?? ended.Outcome ?? FileJobOutcomes.Error, ended.Message ?? "The undo failed.");
    }

    /// <inheritdoc />
    public async Task<TrackNamesFileJobDto> RetryRestoreAsync(Guid jobId, Guid? by, CancellationToken cancellationToken)
    {
        var job = _runner.Find(jobId) ?? throw PluginException.NotFound("There is no file job with that id.");
        if (job.State != FileJobState.NeedsAttention)
        {
            throw Conflict(NotNeedsAttention, "That job doesn't need attention; there is nothing to put back.");
        }

        if (job.NamesInFile)
        {
            throw Conflict(NamesInFile, "That job's write checked out, so the file is never put back; finish recording the write, or keep the file as it is.");
        }

        if (!_runner.KeepsBackup(job))
        {
            throw Conflict(NoBackup, "That job keeps no backup to put back; keep the file as it is instead.");
        }

        var done = await _runner.RetryRestoreAsync(jobId, by, cancellationToken).ConfigureAwait(false)
            ?? throw Conflict(NotNeedsAttention, "That job was settled meanwhile.");
        return ToDto(done, _runner.KeepsBackup(done));
    }

    /// <inheritdoc />
    public async Task<TrackNamesFileJobDto> FinishRecordingAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var job = _runner.Find(jobId) ?? throw PluginException.NotFound("There is no file job with that id.");
        if (job.State != FileJobState.NeedsAttention)
        {
            throw Conflict(NotNeedsAttention, "That job doesn't need attention; there is nothing to record.");
        }

        if (!job.NamesInFile)
        {
            throw Conflict(NotWritten, "That job's write didn't check out, so there is no write to record; try the restore again, or keep the file as it is.");
        }

        var done = await _runner.FinishRecordingAsync(jobId, cancellationToken).ConfigureAwait(false)
            ?? throw Conflict(NotNeedsAttention, "That job was settled meanwhile.");
        return ToDto(done, false);
    }

    /// <inheritdoc />
    public async Task<TrackNamesFileJobDto> KeepFileAsync(Guid jobId, Guid? by, CancellationToken cancellationToken)
    {
        var job = _runner.Find(jobId) ?? throw PluginException.NotFound("There is no file job with that id.");
        if (job.State != FileJobState.NeedsAttention)
        {
            throw Conflict(NotNeedsAttention, "That job doesn't need attention; there is nothing to settle.");
        }

        if (job.IsMp4 && !job.NamesInFile && !File.Exists(job.Path))
        {
            // Keeping "the file as it is" would keep no file: the original and the copy beside it are the only ones.
            throw Conflict(FileRefusals.FileMissing, "There is no file under the file's name now, so there is nothing to keep as it is: try the restore again, which puts the original back under its name. The original and the copy beside it are kept.");
        }

        var done = await _runner.DiscardBackupAsync(jobId, by, cancellationToken).ConfigureAwait(false)
            ?? throw Conflict(NotNeedsAttention, "That job was settled meanwhile.");
        return ToDto(done, false);
    }

    /// <inheritdoc />
    public TrackNamesFileJobDto Get(Guid jobId)
        => _runner.Find(jobId) is { } job ? ToDto(job, _runner.KeepsBackup(job), _runner.ProgressOf(job.Id)) : throw PluginException.NotFound("There is no file job with that id.");

    /// <inheritdoc />
    public IReadOnlyList<TrackNamesFileJobDto> List(Guid? itemId)
        => _runner.Jobs.All().Where(j => itemId is null || j.ItemId == itemId).OrderByDescending(j => j.CreatedUtc).Select(j => ToDto(j, j.State == FileJobState.NeedsAttention && _runner.KeepsBackup(j), _runner.ProgressOf(j.Id))).ToList();

    /// <summary>
    /// Gets an item's job that is queued or running, as the API sends it.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The job, or null.</returns>
    public TrackNamesFileJobDto? Active(Guid itemId) => _runner.ActiveFor(itemId) is { } job ? ToDto(job, _runner.KeepsBackup(job), _runner.ProgressOf(job.Id)) : null;

    /// <summary>
    /// Gets the Diagnostics entry: MKVToolNix (where, and its version) and the jobs by state.
    /// </summary>
    /// <returns>The entry.</returns>
    public IDictionary<string, object?> Describe()
    {
        var entry = new Dictionary<string, object?>();
        try
        {
            var found = Task.Run(() => _mkvToolNix.FindAsync(CancellationToken.None)).GetAwaiter().GetResult();
            entry["MkvToolNix"] = found.Found ? "found" : found.Checking ? "checking" : "not found";
            entry["MkvToolNixVersion"] = found.Version;
            entry["MkvToolNixFolder"] = found.Folder;
            entry["MkvToolNixFoundIn"] = found.FoundIn;
            if (found.Problem is not null)
            {
                entry["MkvToolNixProblem"] = found.Problem;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            entry["MkvToolNix"] = "unknown";
            entry["MkvToolNixProblem"] = ex.Message;
        }

        var jobs = _runner.Jobs.All();
        entry["Jobs"] = jobs.Count;
        entry["JobsByState"] = jobs.GroupBy(j => j.State.ToString()).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var attention = jobs.Where(j => j.State == FileJobState.NeedsAttention).ToList();
        if (attention.Count > 0)
        {
            entry["NeedsAttention"] = attention.Select(j => new Dictionary<string, object?>
            {
                ["JobId"] = j.Id.ToString("N", CultureInfo.InvariantCulture),
                ["Path"] = j.Path,
                ["BackupKept"] = _runner.KeepsBackup(j),
                ["NamesInFile"] = j.NamesInFile,
                ["Message"] = j.Message
            }).ToList();
        }

        if (jobs.Count > 0)
        {
            var last = jobs[^1];
            entry["LastJob"] = new Dictionary<string, object?>
            {
                ["State"] = last.State.ToString(),
                ["Outcome"] = last.Outcome,
                ["CreatedUtc"] = last.CreatedUtc
            };
        }

        return entry;
    }

    /// <summary>
    /// Gets a job as the API sends it.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <param name="backupKept">Whether the job keeps a backup to put back.</param>
    /// <param name="progress">How far its long step is (an MP4 copy or check), while it runs.</param>
    /// <returns>The DTO.</returns>
    internal static TrackNamesFileJobDto ToDto(FileJob job, bool backupKept = false, FileJobProgress? progress = null) => new()
    {
        Id = job.Id,
        Kind = job.Kind,
        Container = job.Container,
        ItemId = job.ItemId,
        ItemName = job.ItemName,
        Path = job.Path,
        State = job.State.ToString(),
        Finished = job.IsFinished,
        Written = job.NamesInFile,
        Outcome = job.Outcome,
        Message = job.Message,
        Refusals = job.Refusals.Select(r => new TrackNamesFileRefusalDto { Code = r.Code, Text = r.Text }).ToList(),
        Tracks = job.Tracks.Select(t => new TrackNamesFileJobTrackDto
        {
            AudioPosition = t.AudioPosition,
            Name = t.Name,
            OldName = t.OldName,
            Kind = t.Kind,
            CommentaryFlag = MkvEdit.After(t.FlagBefore, t.Flag)
        }).ToList(),
        CreatedUtc = job.CreatedUtc,
        StartedUtc = job.StartedUtc,
        FinishedUtc = job.FinishedUtc,
        Recovered = job.Recovered,
        UndoOf = job.UndoOf,
        HistoryIds = job.HistoryIds,
        BackupKept = backupKept,
        Percent = !job.IsFinished && progress is not null && progress.State == job.State ? progress.Percent : null,
        RemainingSeconds = !job.IsFinished && progress is not null && progress.State == job.State ? progress.RemainingSeconds : null,
        EstimatedSeconds = !job.IsFinished ? progress?.EstimatedSeconds : null
    };

    // The commentary flag a change asks for: with the setting on, set for a commentary, cleared for another kind; kept
    // otherwise.
    private static FlagChange FlagFor(bool setting, string? kind)
        => !setting || string.IsNullOrEmpty(kind)
            ? FlagChange.Keep
            : string.Equals(kind, CommentaryKind, StringComparison.Ordinal) ? FlagChange.Set : FlagChange.Clear;

    private static PluginException Conflict(string code, string message) => UndoRefusals.Refuse(code, message);

    // Queues a job once no job of the item's is queued or running, checked under one lock with the queueing.
    private FileJob Enqueue(FileJob job)
    {
        lock (_enqueue)
        {
            ThrowIfBusy(job.ItemId);
            return _runner.Enqueue(job);
        }
    }

    private HistoryEntry? History(FileJob job) => job.HistoryIds.Count == 0 ? null : _runner.History.Find(job.HistoryIds[0]);

    private ItemTracks ReadTracks(Video video)
        => TrackReader.FromStreams(video.Id, FileIdentity.FromItem(video), video.RunTimeTicks, video.Container, _rows.Read(video.Id), _store);
}
