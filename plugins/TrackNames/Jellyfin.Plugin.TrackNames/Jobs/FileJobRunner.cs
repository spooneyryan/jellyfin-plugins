using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// Runs the file jobs: one at a time, in the order asked, on one worker. Each job checks everything
/// again (the guards, MKVToolNix, the file's tracks against Jellyfin's), backs the file's changing parts up, runs
/// mkvpropedit with Jellyfin's library watcher kept off the file, checks the result with <c>mkvmerge -J</c> and ffprobe,
/// and puts the backup back on any failure; a write that checked out lets the kept name go, records the history and
/// sets the new names in Jellyfin's records (<see cref="IItemUpdater"/>: no refresh).
/// </summary>
/// <remarks>
/// <para>One job at a time, for the whole server: a second job (another item's too) waits in the queue. That keeps one
/// write per file at a time without a lock per file, keeps a disk from two writes at once, and makes a job on
/// the same item after a write see Jellyfin's rows as the write left them.</para>
/// <para>Before taking a job the worker recovers the jobs a stop interrupted (<see cref="RecoverAsync"/>). A job's state
/// is saved durably (<see cref="DurableFiles"/>), and the <see cref="FileJobState.Writing"/> state is on the disk before
/// mkvpropedit starts. Whatever fails, the worker goes on with the next job; a job whose state can't be saved is ended
/// in memory and put right at the next start.</para>
/// </remarks>
internal sealed partial class FileJobRunner : IDisposable
{
    /// <summary>How many times a restore is tried before the job needs attention.</summary>
    public const int RestoreTries = 3;

    /// <summary>The refusal's text for a file whose earlier write needs attention.</summary>
    internal const string NeedsAttentionText = "An earlier write into this file failed and its backup is kept until it is settled; put the backup back or keep the file as it is from Track Names' History tab first. Names can be kept in Jellyfin meanwhile.";

    /// <summary>How long a restore waits before it tries again (a player that opened the file for writing, an
    /// antivirus scan).</summary>
    public static readonly TimeSpan RestoreRetryDelay = TimeSpan.FromSeconds(1);

    private const string NotShownYet = "The names are in the file; Jellyfin's records couldn't be updated, so it shows them after its next refresh of the item.";

    private const string WrittenNotRecordedEnd = "The write is never undone: Track Names records it at the next start, or settle it with Finish recording in Track Names' History tab.";

    private readonly FileJobStore _jobs;
    private readonly FileWriteCheck _check;
    private readonly MkvToolNixLocator _mkvToolNix;
    private readonly MkvTools _tools;
    private readonly WatcherScopes _watcher;
    private readonly IItemUpdater _updater;
    private readonly FileWriteRecorder _recorder;
    private readonly OverrideStore _store;
    private readonly StreamRows _rows;
    private readonly AuditLog _history;
    private readonly Func<ILibraryManager?> _library;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _startLock = new();
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly TaskCompletionSource _recovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<Guid, bool> _asked = new();
    private readonly ConcurrentDictionary<Guid, FileJobProgress> _progress = new();
    private readonly Mp4Tools? _mp4;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _worker;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileJobRunner"/> class.
    /// </summary>
    /// <param name="jobs">The jobs' store.</param>
    /// <param name="check">The guards.</param>
    /// <param name="mkvToolNix">Finds MKVToolNix.</param>
    /// <param name="tools">Runs mkvmerge, mkvpropedit and ffprobe.</param>
    /// <param name="watcher">Keeps Jellyfin's library watcher off a file while it is written.</param>
    /// <param name="updater">Sets the new names in Jellyfin's records.</param>
    /// <param name="recorder">Records a write that checked out.</param>
    /// <param name="store">The names kept in Jellyfin.</param>
    /// <param name="rows">Jellyfin's stored streams.</param>
    /// <param name="history">The audit log.</param>
    /// <param name="library">Gets Jellyfin's library.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock; by default the system's.</param>
    /// <param name="mp4">Runs Jellyfin's ffmpeg and ffprobe for the MP4 writer; without it MP4 jobs are refused.</param>
    public FileJobRunner(
        FileJobStore jobs,
        FileWriteCheck check,
        MkvToolNixLocator mkvToolNix,
        MkvTools tools,
        WatcherScopes watcher,
        IItemUpdater updater,
        FileWriteRecorder recorder,
        OverrideStore store,
        StreamRows rows,
        AuditLog history,
        Func<ILibraryManager?> library,
        ILogger logger,
        TimeProvider? time = null,
        Mp4Tools? mp4 = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(mkvToolNix);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(watcher);
        ArgumentNullException.ThrowIfNull(updater);
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(logger);
        _jobs = jobs;
        _check = check;
        _mkvToolNix = mkvToolNix;
        _tools = tools;
        _watcher = watcher;
        _updater = updater;
        _recorder = recorder;
        _store = store;
        _rows = rows;
        _history = history;
        _library = library;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _mp4 = mp4;
    }

    /// <summary>Why a backup is put back.</summary>
    private enum RestoreRun
    {
        /// <summary>A write that failed or didn't check out, in this run.</summary>
        Now,

        /// <summary>A job a stop interrupted, at the next start.</summary>
        Recovered,

        /// <summary>A start's new try at a job that needs attention: a history line only when it settles.</summary>
        Retry,

        /// <summary>An administrator's "Try the restore again".</summary>
        Asked
    }

    /// <summary>Gets the jobs' store.</summary>
    public FileJobStore Jobs => _jobs;

    /// <summary>Gets the audit log.</summary>
    public AuditLog History => _history;

    /// <summary>Gets the programs the jobs run.</summary>
    public MkvTools Tools => _tools;

    /// <summary>Gets the programs the MP4 jobs run, when set.</summary>
    public Mp4Tools? Mp4Tools => _mp4;

    /// <summary>Gets or sets how long a restore waits before it tries again; tests wait less.</summary>
    public TimeSpan RestoreDelay { get; set; } = RestoreRetryDelay;

    /// <summary>Gets or sets how long the next start waits for a copy an ffmpeg may still be writing (one that outlived
    /// the server) before it says the copy is left; tests wait less.</summary>
    public TimeSpan StillWrittenWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets a task that ends when the startup recovery has run.</summary>
    public Task Recovered => _recovered.Task;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Starts the worker, which recovers the interrupted jobs first; does nothing when it runs already.
    /// </summary>
    public void Start()
    {
        lock (_startLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _worker ??= Task.Run(WorkAsync);
        }
    }

    /// <summary>
    /// Queues a job: saves it (<see cref="FileJobState.Queued"/>) and starts the worker.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <returns>The job as saved.</returns>
    public FileJob Enqueue(FileJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        _asked[job.Id] = true;
        job = Save(job with { State = FileJobState.Queued });
        Start();
        _queue.Writer.TryWrite(job.Id);
        return job;
    }

    /// <summary>
    /// Gets a job.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <returns>The job, or null.</returns>
    public FileJob? Find(Guid jobId) => _jobs.Find(jobId);

    /// <summary>
    /// Gets the job of an item that hasn't ended, if any.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The job, or null.</returns>
    public FileJob? ActiveFor(Guid itemId) => _jobs.All().FirstOrDefault(j => j.ItemId == itemId && !j.IsFinished);

    /// <summary>
    /// Gets a job that needs attention and still keeps a backup to put back for a file: no other write goes into the
    /// file until it is settled (the backup put back, or discarded). A job whose write checked out isn't one: its
    /// leftover backup is never put back.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="except">A job not to count (the one asking).</param>
    /// <returns>The job, or null.</returns>
    public FileJob? HoldingBackupFor(string? path, Guid? except = null)
        => string.IsNullOrEmpty(path)
            ? null
            : _jobs.All().FirstOrDefault(j => j.Id != except && j.State == FileJobState.NeedsAttention && FileIdentity.SamePath(j.Path, path) && KeepsBackup(j));

    /// <summary>
    /// Gets whether a job keeps a backup in its folder.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <returns>Whether it does.</returns>
    public bool HasBackup(Guid jobId) => MkvBackup.HasFiles(_jobs.FolderOf(jobId));

    /// <summary>
    /// Gets whether a job keeps a backup that may be put back: its folder has one, and its write never checked out.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <returns>Whether it does.</returns>
    public bool KeepsBackup(FileJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return !job.NamesInFile && (job.IsMp4 ? HasMp4Files(job) : HasBackup(job.Id));
    }

    /// <summary>
    /// Waits until a job is as wanted.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="until">What is waited for.</param>
    /// <param name="cancellationToken">Stops waiting (not the job).</param>
    /// <returns>The job as it is then.</returns>
    /// <exception cref="InvalidOperationException">There is no such job.</exception>
    public async Task<FileJob> WaitAsync(Guid jobId, Func<FileJob, bool> until, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(until);
        while (true)
        {
            var changed = Volatile.Read(ref _changed).Task;
            var job = _jobs.Find(jobId) ?? throw new InvalidOperationException("There is no such file job.");
            if (until(job))
            {
                return job;
            }

            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Puts right the jobs a stop interrupted, once, before any new job runs:
    /// <list type="bullet">
    /// <item><description>a job that hadn't started to write ends as <see cref="FileJobOutcomes.Interrupted"/>, after its
    /// backup (when one was taken) is compared with the file, which is put back when they differ;</description></item>
    /// <item><description>a write that was running is checked as a write is right after mkvpropedit (every track, by
    /// <c>mkvmerge -J</c> and ffprobe, against the tracks saved before the write) and finished when it checks out,
    /// otherwise its backup is put back;</description></item>
    /// <item><description>a restore that was running is done again (or, its backup gone, the file is compared with
    /// what was backed up);</description></item>
    /// <item><description>a write that checked out is recorded (again: the recording doesn't record twice) and shown in
    /// Jellyfin, when the file is still as written; a leftover backup of it is deleted, never put back;</description></item>
    /// <item><description>a job that needs attention gets one more try (its restore, or its recording), logged only when
    /// it settles;</description></item>
    /// <item><description>a job that ended, stopped before its backup was deleted, has it deleted.</description></item>
    /// </list>
    /// Every job ends settled or <see cref="FileJobState.NeedsAttention"/>, so no item stays busy.
    /// </summary>
    /// <param name="cancellationToken">Stops the recovery.</param>
    /// <returns>A task.</returns>
    public async Task RecoverAsync(CancellationToken cancellationToken)
    {
        // Only the jobs an earlier run left: one asked for since this start waits in the queue.
        foreach (var job in _jobs.All().Where(j => !_asked.ContainsKey(j.Id) && (!j.IsFinished || NeedsAnotherTry(j))).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await RecoverOneAsync(job, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (job.State == FileJobState.NeedsAttention)
                {
                    _logger.LogDebug(ex, "Track Names' new try at the file job {JobId} ({Path}) failed; it still needs attention", Id(job.Id), job.Path);
                }
                else
                {
                    _logger.LogError(ex, "Track Names couldn't put right the interrupted file job {JobId} ({Path})", Id(job.Id), job.Path);
                    EndUnsettled(job, "Jellyfin stopped during the job, and Track Names couldn't put it right at the next start (" + ex.Message + ").");
                }
            }
        }

        // A job that ended (its end saved) with its backup still there: stopped between the save and the delete.
        foreach (var job in _jobs.All().Where(j => j.IsFinished && j.State != FileJobState.NeedsAttention && HasBackup(j.Id)).ToList())
        {
            MkvBackup.Delete(_jobs.FolderOf(job.Id));
        }

        // An MP4 job that ended with its .tntmp or .tnbak still beside the file: removed when the file under the name is
        // the one the job left there (never by a rename).
        foreach (var job in _jobs.All().Where(j => j.IsFinished && j.State != FileJobState.NeedsAttention && HasMp4Files(j)).ToList())
        {
            await EndMp4FilesAsync(job).ConfigureAwait(false);
        }

        try
        {
            _jobs.Prune(Now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Track Names couldn't remove old file jobs");
        }
    }

    /// <summary>
    /// Tries a job's restore again (an administrator's "Try the restore again"): the backup is written back when the
    /// file's video and audio data are still the ones backed up. Recorded in the history either way.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="by">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the worker.</param>
    /// <returns>The job, ended <see cref="FileJobOutcomes.Restored"/> or still needing attention; null when it isn't a
    /// job that needs attention with a backup kept to put back (a job whose write checked out never is).</returns>
    public async Task<FileJob?> RetryRestoreAsync(Guid jobId, Guid? by, CancellationToken cancellationToken)
    {
        Start();
        await Recovered.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var job = _jobs.Find(jobId);
            if (job is null || job.State != FileJobState.NeedsAttention || !KeepsBackup(job) || job.Path is null)
            {
                return null;
            }

            if (job.IsMp4)
            {
                return await PutBackMp4Async(job, "an administrator asked for the restore again", RestoreRun.Asked, by).ConfigureAwait(false);
            }

            var backup = job.Backup ?? MkvBackup.ReadInfo(_jobs.FolderOf(jobId));
            return await RestoreAfterAsync(job with { Backup = backup }, "an administrator asked for the restore again", RestoreRun.Asked, by, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Settles a job that needs attention by keeping the file as it is now (an administrator's "Keep the file as it is
    /// now"). A job whose write checked out (the names are in the file) has its write recorded as written, then its
    /// leftover backup deleted; if even the recording fails, it ends <see cref="FileJobOutcomes.WrittenNotShownYet"/>
    /// all the same. Any other job ends <see cref="FileJobOutcomes.BackupDiscarded"/>, then its backup is deleted.
    /// Recorded in the history.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="by">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the worker.</param>
    /// <returns>The job, ended; null when it isn't a job that needs attention.</returns>
    public async Task<FileJob?> DiscardBackupAsync(Guid jobId, Guid? by, CancellationToken cancellationToken)
    {
        Start();
        await Recovered.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var job = _jobs.Find(jobId);
            if (job is null || job.State != FileJobState.NeedsAttention)
            {
                return null;
            }

            if (job.NamesInFile)
            {
                var ended = await RecordWrittenAsync(job, cancellationToken).ConfigureAwait(false);
                if (ended.State != FileJobState.NeedsAttention)
                {
                    return ended;
                }

                var kept = "An administrator kept the file as it is now: the names are in it, but the write couldn't be recorded (" + ended.Message + ").";
                job = Finish(ended, FileJobState.Done, FileJobOutcomes.WrittenNotShownYet, kept);
                RecordRestore(job, HistoryKinds.BackupDiscarded, kept, HistorySources.Manual, by);
                return job;
            }

            if (job.IsMp4)
            {
                return DiscardMp4(job, by);
            }

            var hadBackup = HasBackup(jobId);
            var message = hadBackup
                ? "An administrator kept the file as it is now; the backup taken before the write was discarded."
                : "An administrator kept the file as it is now (there was no backup left to put back).";
            job = Save(job with { State = FileJobState.Failed, Outcome = FileJobOutcomes.BackupDiscarded, Message = message, FinishedUtc = Now });
            MkvBackup.Delete(_jobs.FolderOf(jobId));
            _logger.LogWarning("Track Names discarded the backup of {Path}, as asked: the file stays as it is (job {JobId})", job.Path, Id(job.Id));
            RecordRestore(job, HistoryKinds.BackupDiscarded, message, HistorySources.Manual, by);
            return job;
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Finishes a job that needs attention because its write checked out but couldn't be recorded (an administrator's
    /// "Finish recording"): the leftover backup deleted, then the write recorded and shown in Jellyfin as at a start.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="cancellationToken">Stops waiting for the worker.</param>
    /// <returns>The job, ended, or still needing attention with the new reason; null when it isn't a job that needs
    /// attention with its names in the file.</returns>
    public async Task<FileJob?> FinishRecordingAsync(Guid jobId, CancellationToken cancellationToken)
    {
        Start();
        await Recovered.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var job = _jobs.Find(jobId);
            return job is null || job.State != FileJobState.NeedsAttention || !job.NamesInFile
                ? null
                : await RecordWrittenAsync(job, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_startLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _queue.Writer.TryComplete();
        _stopping.Cancel();
        try
        {
            _worker?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // Stopped.
        }

        _stopping.Dispose();
        _turn.Dispose();
    }

    // Whether two names are the same, a missing one and an empty one alike.
    internal static bool SameName(string? a, string? b) => string.Equals(Blank(a), Blank(b), StringComparison.Ordinal);

    private static string? Blank(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static string Id(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    private static string Say(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    // A job that needs attention gets one try at each start: its recording (the names are in the file), or its restore
    // (a backup kept).
    private bool NeedsAnotherTry(FileJob job)
        => job.State == FileJobState.NeedsAttention && (job.NamesInFile || HasBackup(job.Id) || HasMp4Files(job));

    private async Task WorkAsync()
    {
        var token = _stopping.Token;
        try
        {
            await RecoverAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Track Names' recovery of interrupted file jobs failed");
        }
        finally
        {
            _recovered.TrySetResult();
        }

        try
        {
            await foreach (var id in _queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await _turn.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await RunOneAsync(id, token).ConfigureAwait(false);
                }
                finally
                {
                    _turn.Release();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (ChannelClosedException)
        {
            // Stopping.
        }
    }

    // One job off the queue; nothing it throws ends the worker.
    private async Task RunOneAsync(Guid id, CancellationToken token)
    {
        FileJob? job = null;
        try
        {
            job = _jobs.Find(id);
            if (job is null || job.State != FileJobState.Queued)
            {
                return;
            }

            await RunAsync(job, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Track Names' file job {JobId} failed ({Path})", Id(id), job?.Path);
            if (job is not null)
            {
                await EndAfterErrorAsync(job, ex, token).ConfigureAwait(false);
            }
        }
    }

    // A job that failed unexpectedly: a backup taken (and not let go after a checked write) is compared with the file and
    // put back when they differ; otherwise the job ends Error. Never throws but for Jellyfin stopping: the job is ended
    // in memory at least, so the queue moves on.
    private async Task EndAfterErrorAsync(FileJob asked, Exception error, CancellationToken token)
    {
        var job = _jobs.Find(asked.Id) ?? asked;
        try
        {
            if (job.IsFinished)
            {
                return;
            }

            if (job.IsMp4)
            {
                await EndMp4AfterErrorAsync(job, error).ConfigureAwait(false);
                return;
            }

            var folder = _jobs.FolderOf(job.Id);
            if (!job.NamesInFile && MkvBackup.HasFiles(folder) && (job.Backup ?? MkvBackup.ReadInfo(folder)) is { } backup && job.Path is not null)
            {
                if (job.State == FileJobState.Checking && MkvBackup.Matches(job.Path, backup))
                {
                    // mkvpropedit never ran (its Writing state couldn't be saved): the file is as backed up.
                    Finish(job, FileJobState.Failed, FileJobOutcomes.Error, "The job failed before the write (" + error.Message + "). Nothing was changed.");
                    MkvBackup.Delete(folder);
                    return;
                }

                await RestoreAfterAsync(job with { Backup = backup }, "Track Names failed during the write: " + error.Message, RestoreRun.Now, null, token).ConfigureAwait(false);
                return;
            }

            Finish(
                job,
                job.NamesInFile ? FileJobState.NeedsAttention : FileJobState.Failed,
                FileJobOutcomes.Error,
                job.NamesInFile ? WrittenNotRecorded(error.Message) : "The job failed (" + error.Message + "). Nothing was changed.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Track Names couldn't end the failed file job {JobId} ({Path})", Id(job.Id), job.Path);
            EndUnsettled(_jobs.Find(job.Id) ?? job, "The job failed (" + error.Message + "), and so did putting it right (" + ex.Message + ").");
        }
    }

    // The last way out for a job that couldn't be put right: NeedsAttention when its names are in the file (to be
    // recorded) or a backup is kept (to be put back), otherwise Failed with Error; saved if it can be, in memory at
    // least. Never throws.
    private void EndUnsettled(FileJob job, string message)
    {
        try
        {
            if (job.IsFinished)
            {
                return;
            }

            var kept = KeepsBackup(job);
            Finish(
                job,
                kept || job.NamesInFile ? FileJobState.NeedsAttention : FileJobState.Failed,
                kept ? FileJobOutcomes.RestoreFailed : FileJobOutcomes.Error,
                message + (kept
                    ? " The backup is kept; settle the job from Track Names' History tab."
                    : job.NamesInFile ? " " + WrittenNotRecordedEnd : string.Empty));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Track Names couldn't end the file job {JobId}", Id(job.Id));
        }
    }

    // A save that must be on the disk before the job goes on (Queued, and Writing before mkvpropedit starts): throws when
    // it can't be.
    private FileJob Save(FileJob job)
    {
        _jobs.Save(job);
        Changed();
        return job;
    }

    // A save the job goes on without: when the file can't be written, the state is kept in memory (so nothing waits on
    // the job for ever) and the state on the disk, an earlier one, is put right at the next start.
    private FileJob SaveOrRemember(FileJob job)
    {
        try
        {
            _jobs.Save(job);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Track Names couldn't save the state of file job {JobId} ({State}); it is kept in memory", Id(job.Id), job.State);
            _jobs.Remember(job);
        }

        Changed();
        return job;
    }

    private void Changed() => Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private FileJob Finish(FileJob job, FileJobState state, string outcome, string message, IReadOnlyList<FileRefusal>? refusals = null)
        => SaveOrRemember(job with { State = state, Outcome = outcome, Message = message, Refusals = refusals ?? job.Refusals, FinishedUtc = Now });

    private FileJob Refuse(FileJob job, IReadOnlyList<FileRefusal> refusals)
        => Finish(job, FileJobState.Failed, FileJobOutcomes.Refused, string.Join(" ", refusals.Select(r => r.Text)), refusals);

    private FileJob Refuse(FileJob job, string code, string text) => Refuse(job, [new FileRefusal(code, text)]);

    // The item, when it is still the job's: in the library, with the same file.
    private Video? Item(FileJob job)
        => _library()?.GetItemById(job.ItemId) is Video video && FileIdentity.SamePath(video.Path, job.Path) ? video : null;

    private async Task RunAsync(FileJob job, CancellationToken token)
    {
        var item = Item(job);
        job = Save(job with
        {
            State = FileJobState.Checking,
            StartedUtc = Now,
            Container = item is null ? job.Container : FileContainers.Classify(item.Path, item.Container)
        });
        if (item is null)
        {
            Refuse(job, FileRefusals.ItemChanged, "The item is no longer in the library, or its file moved since the write was asked for. Nothing was changed.");
            return;
        }

        if (HoldingBackupFor(item.Path, job.Id) is not null)
        {
            Refuse(job, FileRefusals.NeedsAttention, NeedsAttentionText);
            return;
        }

        if (job.IsMp4)
        {
            await RunMp4Async(job, item, token).ConfigureAwait(false);
            return;
        }

        var (checkedJob, ready) = await CheckAsync(job, item, token).ConfigureAwait(false);
        job = checkedJob;
        if (ready is null)
        {
            return;
        }

        // The watcher stays off the file until Jellyfin's records have the new names too.
        using var quiet = _watcher.Open(ready.Path);
        job = await WriteAsync(job, ready, token).ConfigureAwait(false);
        if (job.State == FileJobState.Recording)
        {
            await FinishWrittenAsync(job, item, recovered: false, token).ConfigureAwait(false);
        }
    }

    // The check before the write: everything checked again, the tracks matched, each track's change worked out
    // against what the file has now. Returns the job ready to write (its tracks' UIDs, names and flags filled in), or the
    // job ended (refused, or nothing to write).
    private async Task<(FileJob Job, Ready? Ready)> CheckAsync(FileJob job, Video item, CancellationToken token)
    {
        var path = item.Path!;
        var guards = await _check.CheckAsync(item, token).ConfigureAwait(false);
        if (guards.Container != FileContainers.Mkv)
        {
            return (Refuse(job, FileRefusals.UnsupportedContainer, FileContainers.WhyNot(path, item.Container) + " Nothing was changed."), null);
        }

        if (!guards.Available)
        {
            return (Refuse(job, Refusals(guards)), null);
        }

        var folder = guards.MkvToolNix?.Folder;
        if (string.IsNullOrEmpty(folder))
        {
            return (Refuse(job, FileRefusals.NoMkvToolNix, "MKVToolNix wasn't found. Nothing was changed."), null);
        }

        var (file, problem) = await _tools.IdentifyAsync(folder, path, token).ConfigureAwait(false);
        if (file is null)
        {
            return (Refuse(job, MkvTrackMatch.NotMatroska, problem + " Nothing was changed."), null);
        }

        var rows = _rows.Read(item.Id);
        var tracks = TrackReader.FromStreams(item.Id, FileIdentity.FromItem(item), item.RunTimeTicks, item.Container, rows, _store);
        var fileTitles = tracks.Tracks.ToDictionary(t => t.AudioPosition, t => t.FileTitle);
        if (MkvTrackMatch.Compare(file, rows, fileTitles) is { } differ)
        {
            return (Refuse(job, [differ]), null);
        }

        var audio = file.AudioTracks;
        var record = _store.Find(item.Id);
        var changes = new List<FileJobTrack>();
        var edits = new List<MkvEdit>();
        foreach (var change in job.Tracks)
        {
            if (change.AudioPosition < 1 || change.AudioPosition > audio.Count)
            {
                return (Refuse(job, MkvTrackMatch.TracksDiffer, Say($"The file has no audio track {change.AudioPosition}. Nothing was changed.")), null);
            }

            var track = audio[change.AudioPosition - 1];
            if (track.Uid is null)
            {
                return (Refuse(job, MkvTrackMatch.TracksDiffer, Say($"MKVToolNix reads no UID for audio track {change.AudioPosition}, so the write can't name it. Nothing was changed.")), null);
            }

            if (MkvTrackMatch.CheckTitleTag(change.AudioPosition, track) is { } tag)
            {
                return (Refuse(job, [tag]), null);
            }

            if (job.Kind == FileJob.KindUndo && CheckUndo(job, change, track, record) is { } undoRefusal)
            {
                return (Refuse(job, [undoRefusal]), null);
            }

            // A flag change is worked out against the flag the file has now: Set, Clear or Remove wants one value, which
            // may be there already. A Clear (a kind other than commentary) is nothing to do for a track that has no flag.
            var flag = change.Flag == FlagChange.Keep || (change.Flag == FlagChange.Clear && track.FlagCommentary is not true)
                ? FlagChange.Keep
                : MkvEdit.Between(track.FlagCommentary, MkvEdit.After(track.FlagCommentary, change.Flag));
            var shown = change.ShownBefore ?? (change.AudioPosition <= tracks.Tracks.Count ? tracks.Tracks[change.AudioPosition - 1].StoredTitle : null);
            var worked = change with { Uid = track.Uid, OldName = track.Name, FlagBefore = track.FlagCommentary, Flag = flag, ShownBefore = shown };
            changes.Add(worked);
            if (!SameName(track.Name, change.Name) || flag != FlagChange.Keep)
            {
                edits.Add(new MkvEdit(track.Uid, Blank(change.Name), flag));
            }
        }

        job = Save(job with { Tracks = changes });
        if (edits.Count == 0)
        {
            return (Finish(job, FileJobState.Done, FileJobOutcomes.NoChange, "The file has those names already; nothing was written."), null);
        }

        var (streams, probeProblem) = await _tools.ProbeAsync(path, token).ConfigureAwait(false);
        if (streams is null)
        {
            return (Refuse(job, FileRefusals.ProbeFailed, probeProblem + " Nothing was changed."), null);
        }

        // Right before the write: the guards once more (playback, the file open elsewhere, links, read-only, ...).
        var again = await _check.CheckAsync(item, token).ConfigureAwait(false);
        if (!again.Available)
        {
            return (Refuse(job, Refusals(again)), null);
        }

        return (job, new Ready(folder, path, file, streams, edits));
    }

    // An undo's own checks: the track the write named is the one at that position, with the name the write left, and
    // Jellyfin keeps the name the write left (none, or the one an undo kept again).
    private FileRefusal? CheckUndo(FileJob job, FileJobTrack change, MkvTrack track, OverrideItemRecord? record)
    {
        if (!string.Equals(track.Uid, change.Uid, StringComparison.Ordinal))
        {
            return new FileRefusal(FileRefusals.TrackChanged, Say($"Audio track {change.AudioPosition} isn't the track the write changed any more (the file was remuxed or replaced since). Nothing was changed."));
        }

        if (!SameName(track.Name, change.ExpectedName))
        {
            return new FileRefusal(FileRefusals.RenamedSince, Say($"Audio track {change.AudioPosition} is named \"{track.Name}\" in the file now, not \"{change.ExpectedName}\" as the write left it. Nothing was changed."));
        }

        var kept = record?.Track(change.AudioPosition)?.Name;
        return SameName(kept, change.KeptAfter)
            ? null
            : new FileRefusal(FileRefusals.RenamedSince, Say($"Audio track {change.AudioPosition} was renamed in Jellyfin since. Nothing was changed."));
    }

    private static List<FileRefusal> Refusals(Api.Models.TrackNamesFileWriteDto guards)
        => guards.Refusals.Select(r => new FileRefusal(r.Code, r.Text)).ToList();

    // The write: back the file up, save the Writing state (on the disk before mkvpropedit starts), write, check; on any
    // failure put the backup back.
    private async Task<FileJob> WriteAsync(FileJob job, Ready ready, CancellationToken token)
    {
        var folder = _jobs.FolderOf(job.Id);
        MkvBackupInfo backup;
        try
        {
            backup = MkvBackup.Take(ready.Path, folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MkvBackup.Delete(folder);
            _logger.LogWarning(ex, "Track Names couldn't back up {Path} before a write", ready.Path);
            return Refuse(job, FileRefusals.Backup, "The file couldn't be backed up before the write (" + ex.Message + "). Nothing was changed.");
        }

        var before = FileIdentity.FromFileSystem(ready.Path) is { } identity ? identity with { Sample = FileSample.Of(ready.Path) } : null;
        try
        {
            job = Save(job with { State = FileJobState.Writing, Backup = backup, FileBefore = before, TracksBefore = ready.Tracks, StreamsBefore = ready.Streams });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without its state on the disk a stop couldn't be put right: no write.
            _logger.LogWarning(ex, "Track Names couldn't save the state of file job {JobId} before the write; nothing was written", Id(job.Id));
            job = Finish(job, FileJobState.Failed, FileJobOutcomes.Error, "The job's state couldn't be saved before the write (" + ex.Message + "). Nothing was changed.");
            MkvBackup.Delete(folder);
            return job;
        }

        _logger.LogInformation("Track Names is writing names into {Path} (job {JobId})", ready.Path, Id(job.Id));
        string? problem;
        try
        {
            var (exitCode, timedOut, errors) = await _tools.EditAsync(ready.Folder, ready.Path, ready.Edits).ConfigureAwait(false);
            job = SaveOrRemember(job with { State = FileJobState.Verifying });
            problem = timedOut
                ? "mkvpropedit didn't end in time and was stopped"
                : exitCode >= 2 || exitCode < 0
                    ? Say($"mkvpropedit failed (exit code {exitCode})") + (errors is null ? string.Empty : ": " + errors)
                    : await VerifyAsync(job, ready, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            problem = "the write failed: " + ex.Message;
        }
        catch (OperationCanceledException)
        {
            // Jellyfin is stopping: put the file back now rather than at the next start.
            problem = "Jellyfin stopped during the check";
        }

        if (problem is not null)
        {
            return await RestoreAfterAsync(job, problem, RestoreRun.Now, null, token).ConfigureAwait(false);
        }

        var after = FileIdentity.FromFileSystem(ready.Path) is { } written ? written with { Sample = FileSample.Of(ready.Path) } : null;

        // Saved before the backup goes: a stop between leaves a written job with a backup, which the recovery lets go.
        job = Save(job with
        {
            State = FileJobState.Recording,
            WriteChecked = true,
            FileAfter = after,
            HistoryIds = job.Tracks.Select(_ => Guid.NewGuid()).ToList()
        });
        MkvBackup.Delete(folder);
        _logger.LogInformation("Track Names wrote names into {Path} and checked them (job {JobId})", ready.Path, Id(job.Id));
        return job;
    }

    // The check after the write: mkvmerge -J reads the same tracks with only the names and flags asked for changed, and Jellyfin's
    // ffprobe reads the same streams with the new titles and dispositions.
    private async Task<string?> VerifyAsync(FileJob job, Ready ready, CancellationToken token)
    {
        var (after, problem) = await _tools.IdentifyAsync(ready.Folder, ready.Path, token).ConfigureAwait(false);
        if (after is null)
        {
            return "mkvmerge couldn't read the file after the write: " + problem;
        }

        if (!after.ReadsCleanly)
        {
            return "mkvmerge doesn't read the file as a whole Matroska file after the write" + (after.Errors.Count > 0 ? " (" + string.Join("; ", after.Errors) + ")" : string.Empty);
        }

        var before = ready.Tracks.Tracks;
        if (after.Tracks.Count != before.Count)
        {
            return Say($"the file has {after.Tracks.Count} tracks after the write and had {before.Count}");
        }

        for (var i = 0; i < before.Count; i++)
        {
            var was = before[i];
            var now = after.Tracks[i];
            if (was.Type != now.Type || was.Uid != now.Uid || was.CodecId != now.CodecId || was.Channels != now.Channels
                || was.Language != now.Language || was.LanguageIetf != now.LanguageIetf || was.TagTitle != now.TagTitle)
            {
                return Say($"track {i} isn't the same track after the write");
            }

            var change = was.Type == MkvTrackList.Audio ? job.Tracks.FirstOrDefault(t => t.Uid == was.Uid) : null;
            var name = change is null ? was.Name : change.Name;
            var flag = change is null ? was.FlagCommentary : MkvEdit.After(change.FlagBefore, change.Flag);
            if (!SameName(now.Name, name))
            {
                return Say($"track {i} is named \"{now.Name}\" after the write, not \"{name}\"");
            }

            if ((now.FlagCommentary ?? false) != (flag ?? false))
            {
                return Say($"track {i}'s commentary flag isn't as asked after the write");
            }
        }

        var (streams, probeProblem) = await _tools.ProbeAsync(ready.Path, token).ConfigureAwait(false);
        if (streams is null)
        {
            return "ffprobe couldn't read the file after the write: " + probeProblem;
        }

        return CompareProbes(job, ready.Streams, streams);
    }

    // What Jellyfin will read: the same streams, the changed audio tracks with their new titles and commentary
    // dispositions, every other stream's title as it was.
    private static string? CompareProbes(FileJob job, ProbedStreams before, ProbedStreams after)
    {
        if (after.Streams.Count != before.Streams.Count)
        {
            return Say($"ffprobe reads {after.Streams.Count} streams after the write and read {before.Streams.Count}");
        }

        var audioPosition = 0;
        for (var i = 0; i < before.Streams.Count; i++)
        {
            var was = before.Streams[i];
            var now = after.Streams[i];
            if (was.CodecType != now.CodecType || was.CodecName != now.CodecName || was.Channels != now.Channels || was.AttachedPicture != now.AttachedPicture)
            {
                return Say($"ffprobe reads stream {i} as another stream after the write");
            }

            var change = string.Equals(was.CodecType, "audio", StringComparison.Ordinal)
                ? job.Tracks.FirstOrDefault(t => t.AudioPosition == ++audioPosition)
                : null;
            var title = change is null ? was.Title : change.Name;
            var comment = change is null ? was.Comment : MkvEdit.After(change.FlagBefore, change.Flag) ?? false;
            if (!SameName(now.Title, title))
            {
                return Say($"ffprobe reads stream {i}'s title as \"{now.Title}\" after the write, not \"{title}\"");
            }

            if (now.Comment != comment)
            {
                return Say($"ffprobe reads stream {i}'s commentary disposition as {now.Comment} after the write");
            }
        }

        return null;
    }

    // Puts the backup back and ends the job: Failed with Restored, or NeedsAttention with the backup kept when even that
    // failed. The end is saved before the backup is deleted. A history line either way, but for a start's new try at a
    // job that needs attention already, which leaves a line (and a log line above Debug) only when it settles.
    private async Task<FileJob> RestoreAfterAsync(FileJob job, string problem, RestoreRun run, Guid? by, CancellationToken token)
    {
        if (job.NamesInFile)
        {
            // Never: the backup of a write that checked out would undo it.
            throw new InvalidOperationException("A write that checked out is never put back.");
        }

        var path = job.Path!;
        var folder = _jobs.FolderOf(job.Id);
        var again = run is RestoreRun.Retry or RestoreRun.Asked;
        if (!again)
        {
            job = SaveOrRemember(job with { State = FileJobState.Restoring, Recovered = job.Recovered || run == RestoreRun.Recovered });
        }

        string? failed;
        using (_watcher.Open(path))
        {
            failed = await TryRestoreAsync(path, folder, job.Backup, token).ConfigureAwait(false);
            if (failed is null)
            {
                await ShowRestoredAsync(job, token).ConfigureAwait(false);
            }
        }

        var source = run == RestoreRun.Asked ? HistorySources.Manual : HistorySources.System;
        if (failed is null)
        {
            var message = run switch
            {
                RestoreRun.Recovered => "Jellyfin stopped during the write (" + problem + "); at the next start the file was put back as it was, byte for byte. Nothing was changed.",
                RestoreRun.Retry => "The file was put back as it was before the write, byte for byte, at a later start (the first restore had failed). Nothing was changed.",
                RestoreRun.Asked => "The file was put back as it was before the write, byte for byte, as an administrator asked. Nothing was changed.",
                _ => "The write didn't check out (" + problem + "); the file was put back as it was, byte for byte. Nothing was changed."
            };
            _logger.LogWarning("Track Names put {Path} back as it was before a write: {Problem} (job {JobId})", path, problem, Id(job.Id));
            job = Finish(job, FileJobState.Failed, FileJobOutcomes.Restored, message);
            MkvBackup.Delete(folder);
            RecordRestore(job, HistoryKinds.Restored, message, source, by);
            return job;
        }

        if (run == RestoreRun.Retry)
        {
            _logger.LogDebug("Track Names' new try at putting {Path} back failed: {Failed}; the job still needs attention (job {JobId})", path, failed, Id(job.Id));
            return job;
        }

        var kept = MkvBackup.HasFiles(folder);
        var first = run == RestoreRun.Asked
            ? "The restore was tried again and failed (" + failed + ")."
            : "The write didn't check out (" + problem + "), and the file couldn't be put back (" + failed + ").";
        var stuck = first + (kept
            ? " The backup is kept in " + folder + "; Track Names tries again at each start. No other write goes into the file until the backup is put back or discarded in Track Names' History tab."
            : " The backup is gone, so the file stays as it is; check it, then settle the job in Track Names' History tab.");
        _logger.LogError("Track Names couldn't put {Path} back: {Problem}; {Failed}. Backup kept: {Kept} in {Folder} (job {JobId})", path, problem, failed, kept, folder, Id(job.Id));
        job = Finish(job, FileJobState.NeedsAttention, FileJobOutcomes.RestoreFailed, stuck);
        RecordRestore(job, HistoryKinds.RestoreFailed, stuck, source, by);
        return job;
    }

    // Writes the backup back, trying again a few times after an error (the file open for writing elsewhere, a scan): null
    // when the file is as backed up (also when it was already), otherwise why not. Throws only when Jellyfin stops
    // between two tries (the job stays Restoring, done at the next start).
    private async Task<string?> TryRestoreAsync(string path, string folder, MkvBackupInfo? backup, CancellationToken token)
    {
        if (backup is null)
        {
            return "there is no backup";
        }

        for (var attempt = 1; ; attempt++)
        {
            string failed;
            try
            {
                if (MkvBackup.Matches(path, backup))
                {
                    return null;
                }

                // A refusal (another file, the backup's files gone or changed) doesn't change by trying again.
                return MkvBackup.Restore(path, folder, backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed = "the file couldn't be written: " + ex.Message;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return "the restore failed: " + ex.Message;
            }

            if (attempt >= RestoreTries)
            {
                return failed;
            }

            await Task.Delay(RestoreDelay, _time, token).ConfigureAwait(false);
        }
    }

    // A restore's history entry. The system's entries (restored, restore-failed) and a discarded backup are recorded
    // once per job: their id comes from the job's and the kind, so a job ended again at a later start (its end couldn't
    // be saved) doesn't add a second line. An administrator's failed try is a line each time.
    private void RecordRestore(FileJob job, string kind, string message, string source, Guid? by)
    {
        var first = job.Tracks.Count > 0 ? job.Tracks[0] : null;
        var once = source == HistorySources.System || kind != HistoryKinds.RestoreFailed;
        var entry = new HistoryEntry
        {
            Id = once ? EntryIdFor(job.Id, kind) : Guid.NewGuid(),
            ChangedUtc = Now,
            ChangedBy = by ?? job.RequestedBy,
            Source = source,
            Kind = kind,
            Where = HistoryWhere.File,
            ItemId = job.ItemId,
            ItemName = job.ItemName,
            VersionName = VersionNames.Of(job.Path),
            Path = job.Path,
            AudioPosition = first?.AudioPosition,
            OldName = first?.OldName,
            NewName = first?.Name,
            Detail = message,
            FileWrite = new HistoryFileWrite
            {
                JobId = job.Id,
                Uid = first?.Uid,
                OldFileName = first?.OldName,
                NewFileName = first?.Name,
                Kind = first?.Kind,
                FlagBefore = first?.FlagBefore,
                FlagAfter = first?.FlagBefore,
                FileBefore = job.FileBefore,
                FileAfter = kind == HistoryKinds.BackupDiscarded ? FileIdentity.FromFileSystem(job.Path) : job.FileBefore
            }
        };
        _ = _history.Record([entry]);
    }

    // The id of a job's one entry of a kind: the first 16 bytes of the SHA-256 of the job's id and the kind.
    internal static Guid EntryIdFor(Guid jobId, string kind)
    {
        var text = System.Text.Encoding.UTF8.GetBytes(Id(jobId) + "/" + kind);
        return new Guid(System.Security.Cryptography.SHA256.HashData(text).AsSpan(0, 16));
    }

    // After a restore: the file is byte for byte as before the write, but its last-write time is the restore's (it is
    // never set back: a backup program that copied the half-written file must see it changed again). Jellyfin's
    // DateModified and Size take the file's time and size, as after a write, so Jellyfin doesn't see a changed file and
    // prune the item's extracted data. Skipped when the item is gone, or the file wasn't touched. Never throws but for
    // Jellyfin stopping.
    private async Task ShowRestoredAsync(FileJob job, CancellationToken token)
    {
        try
        {
            var now = FileIdentity.FromFileSystem(job.Path);
            if (now is null || (job.FileBefore is { } before && FileIdentity.Compare(before, now) == FileIdentityMatch.Same))
            {
                return;
            }

            if (Item(job) is { } item)
            {
                await _updater.ShowAsync(item, new Dictionary<int, string?>(), now, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Track Names couldn't set the restored file's time in Jellyfin's records ({Path}); Jellyfin may read the file again at its next scan", job.Path);
        }
    }

    // After a write that checked out: the records, then Jellyfin's records (the stored titles, the item's file time and
    // size), then a look that Jellyfin shows the names.
    private async Task<FileJob> FinishWrittenAsync(FileJob job, Video item, bool recovered, CancellationToken token)
    {
        await _recorder.RecordAsync(item, job, recovered, token).ConfigureAwait(false);
        job = SaveOrRemember(job with { State = FileJobState.Refreshing, Recovered = job.Recovered || recovered });
        var titles = job.Tracks.GroupBy(t => t.AudioPosition).ToDictionary(g => g.Key, g => g.Last().Keep?.Name ?? g.Last().Name);
        try
        {
            await _updater.ShowAsync(item, titles, job.FileAfter, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Track Names couldn't set the new names in Jellyfin's records after a write into {Path}", item.Path);
            return Finish(job, FileJobState.Done, FileJobOutcomes.WrittenNotShownYet, NotShownYet);
        }

        var audio = TrackReader.OwnAudio(_rows.Read(item.Id));
        var shown = titles.All(t => t.Key <= audio.Count && SameName(audio[t.Key - 1].Title, t.Value));
        var kept = job.Mp4 is { NotKept.Count: > 0 } files ? " " + NotKeptNote(files.NotKept) : string.Empty;
        return shown
            ? Finish(job, FileJobState.Done, FileJobOutcomes.Written, (job.Kind == FileJob.KindUndo ? "The file has its old names again, and Jellyfin shows them." : "The names are in the file, and Jellyfin shows them.") + kept)
            : Finish(job, FileJobState.Done, FileJobOutcomes.WrittenNotShownYet, NotShownYet + kept);
    }

    /// <summary>
    /// Gets what an MP4 copy couldn't keep of the original's file attributes (on Linux its owner, group or permissions,
    /// when the server's account may not set them), in words for the job's message and the history line.
    /// </summary>
    /// <param name="notKept">What wasn't kept (<see cref="Mp4JobFiles.NotKept"/>).</param>
    /// <returns>The sentence.</returns>
    internal static string NotKeptNote(IReadOnlyList<string> notKept)
        => "The new file couldn't keep the original's " + string.Join("; ", notKept.Select(n => n.StartsWith("its ", StringComparison.Ordinal) ? n[4..] : n)) + ": it has the server's instead.";

    private async Task RecoverOneAsync(FileJob job, CancellationToken token)
    {
        if (job.IsMp4)
        {
            await RecoverMp4Async(job, token).ConfigureAwait(false);
            return;
        }

        var folder = _jobs.FolderOf(job.Id);
        var backup = job.Backup ?? MkvBackup.ReadInfo(folder);
        var hasBackup = backup is not null && MkvBackup.HasFiles(folder);
        switch (job.State)
        {
            case FileJobState.Queued:
            case FileJobState.Checking:
                // A backup and a file that differs from it: the write may have started (its Writing state lost), so the
                // file is put back. Otherwise nothing was written.
                if (hasBackup && job.Path is not null && !MkvBackup.Matches(job.Path, backup!))
                {
                    await RestoreAfterAsync(job with { Backup = backup }, "Jellyfin stopped as the write started", RestoreRun.Recovered, null, token).ConfigureAwait(false);
                    return;
                }

                Finish(job with { Recovered = true }, FileJobState.Failed, FileJobOutcomes.Interrupted, "Jellyfin stopped before the write started; nothing was changed. Ask again.");
                MkvBackup.Delete(folder);
                return;
            case FileJobState.Recording:
            case FileJobState.Refreshing:
            case FileJobState.NeedsAttention when job.NamesInFile:
                // The write checked out before the stop (its Recording state is saved before the backup goes): a
                // backup left is only deleted, never put back, and the write is recorded.
                await FinishRecoveredAsync(job, token).ConfigureAwait(false);
                return;
            case FileJobState.NeedsAttention when hasBackup:
                await RestoreAfterAsync(job with { Backup = backup }, "a restore that had failed", RestoreRun.Retry, null, token).ConfigureAwait(false);
                return;
            case FileJobState.NeedsAttention:
                return;
            case FileJobState.Restoring:
                await RestoreAfterAsync(job with { Backup = backup }, "Jellyfin stopped during the restore", RestoreRun.Recovered, null, token).ConfigureAwait(false);
                return;
            default:
                break;
        }

        // Writing or Verifying: the file either has the new names and checks out as a write does (the write ended before
        // the stop), or it gets its backup back.
        var problem = await CheckRecoveredAsync(job, backup, token).ConfigureAwait(false);
        if (problem is null)
        {
            var path = job.Path!;
            job = Save(job with
            {
                State = FileJobState.Recording,
                Recovered = true,
                WriteChecked = true,
                FileAfter = FileIdentity.FromFileSystem(path) is { } written ? written with { Sample = FileSample.Of(path) } : null,
                HistoryIds = job.HistoryIds.Count == job.Tracks.Count ? job.HistoryIds : job.Tracks.Select(_ => Guid.NewGuid()).ToList()
            });
            MkvBackup.Delete(folder);
            _logger.LogInformation("Track Names found the interrupted write into {Path} finished and checked; it is recorded now (job {JobId})", path, Id(job.Id));
            await FinishRecoveredAsync(job, token).ConfigureAwait(false);
            return;
        }

        await RestoreAfterAsync(job with { Backup = backup }, problem, RestoreRun.Recovered, null, token).ConfigureAwait(false);
    }

    // Whether an interrupted write's file checks out as a write does right after mkvpropedit (VerifyAsync, against the
    // tracks and streams saved before the write): null when it does, otherwise why not.
    private async Task<string?> CheckRecoveredAsync(FileJob job, MkvBackupInfo? backup, CancellationToken token)
    {
        if (backup is null || string.IsNullOrEmpty(job.Path))
        {
            return "the job has no backup";
        }

        if (job.TracksBefore is null || job.StreamsBefore is null)
        {
            return "the job doesn't say what the file's tracks were before the write";
        }

        if (!File.Exists(job.Path))
        {
            return "the file isn't there";
        }

        var tools = await _mkvToolNix.FindAsync(token).ConfigureAwait(false);
        if (!tools.Found || string.IsNullOrEmpty(tools.Folder))
        {
            return "MKVToolNix wasn't found to check the file";
        }

        if (!MkvBackup.SameClusters(job.Path, backup))
        {
            return "the file's content isn't the one backed up";
        }

        return await VerifyAsync(job, new Ready(tools.Folder, job.Path, job.TracksBefore, job.StreamsBefore, []), token).ConfigureAwait(false);
    }

    // A write that checked out before the stop: its leftover backup deleted, then the write recorded (again), and
    // Jellyfin's records updated only when the file is still as written (a later write, or another program, may have
    // changed it since; then they are left as they are).
    private async Task FinishRecoveredAsync(FileJob job, CancellationToken token)
    {
        MkvBackup.Delete(_jobs.FolderOf(job.Id));
        if (job.HistoryIds.Count != job.Tracks.Count)
        {
            job = Save(job with { HistoryIds = job.Tracks.Select(_ => Guid.NewGuid()).ToList() });
        }

        var item = Item(job);
        if (item is null)
        {
            Finish(job with { Recovered = true }, FileJobState.Done, FileJobOutcomes.WrittenNotShownYet, "The names are in the file; the item is no longer in the library (or its file moved), so nothing else was recorded.");
            return;
        }

        var changed = await ChangedSinceAsync(job, token).ConfigureAwait(false);
        if (changed is not null)
        {
            await _recorder.RecordAsync(item, job, recovered: true, superseded: true, token).ConfigureAwait(false);
            _logger.LogInformation("Track Names recorded an earlier write into {Path}; the file changed since ({Changed}), so Jellyfin's records were left as they are (job {JobId})", item.Path, changed, Id(job.Id));
            Finish(job with { Recovered = true }, FileJobState.Done, FileJobOutcomes.Superseded, "The names were written into the file and checked, but the file changed since (" + changed + "), so Jellyfin's records were left as they are.");
            return;
        }

        await FinishWrittenAsync(job with { Recovered = true }, item, recovered: true, token).ConfigureAwait(false);
    }

    // A job that needs attention with its names in the file, settled now (by an administrator): recorded as at a start,
    // or left needing attention with the new reason. Never throws but for Jellyfin stopping.
    private async Task<FileJob> RecordWrittenAsync(FileJob job, CancellationToken token)
    {
        try
        {
            if (job.IsMp4)
            {
                await FinishMp4RecoveredAsync(job, token).ConfigureAwait(false);
            }
            else
            {
                await FinishRecoveredAsync(job, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Track Names couldn't record the write into {Path} (job {JobId})", job.Path, Id(job.Id));
            return Finish(_jobs.Find(job.Id) ?? job, FileJobState.NeedsAttention, FileJobOutcomes.Error, WrittenNotRecorded(ex.Message));
        }

        return _jobs.Find(job.Id) ?? job;
    }

    // Whether the file is still as the job wrote it: null when it is, otherwise what changed. Its size and time against
    // the job's FileAfter, then (with MKVToolNix) each written track by its UID and name.
    private async Task<string?> ChangedSinceAsync(FileJob job, CancellationToken token)
    {
        var now = FileIdentity.FromFileSystem(job.Path);
        if (now is null)
        {
            return "the file isn't there";
        }

        if (job.IsMp4)
        {
            return Mp4ChangedSince(job, now);
        }

        if (job.FileAfter is { } after && FileIdentity.Compare(after, now) == FileIdentityMatch.Changed)
        {
            return "its size or time isn't the write's";
        }

        var tools = await _mkvToolNix.FindAsync(token).ConfigureAwait(false);
        if (!tools.Found || string.IsNullOrEmpty(tools.Folder))
        {
            return null;
        }

        var (file, problem) = await _tools.IdentifyAsync(tools.Folder, job.Path!, token).ConfigureAwait(false);
        if (file is null)
        {
            return "mkvmerge can't read it: " + problem;
        }

        foreach (var change in job.Tracks.Where(t => !string.IsNullOrEmpty(t.Uid)))
        {
            var track = file.Tracks.FirstOrDefault(t => string.Equals(t.Uid, change.Uid, StringComparison.Ordinal));
            if (track is null)
            {
                return Say($"it has no track with the UID {change.Uid}");
            }

            if (!SameName(track.Name, change.Name))
            {
                return Say($"track {change.Uid} is named \"{track.Name}\"");
            }
        }

        return null;
    }

    private static string WrittenNotRecorded(string why)
        => "The names are in the file, but Track Names couldn't record the write (" + why + "). " + WrittenNotRecordedEnd;

    /// <summary>A job ready to write: MKVToolNix's folder, the file, what it had, and the changes.</summary>
    private sealed record Ready(string Folder, string Path, MkvTrackList Tracks, ProbedStreams Streams, IReadOnlyList<MkvEdit> Edits);
}
