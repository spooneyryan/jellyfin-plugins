using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.TrackNames.Files;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// The file jobs, one folder each under <c>data/tracknames/jobs</c>: <c>&lt;id&gt;/job.json</c> (written whole to a
/// temporary file, flushed to the disk, then moved over the old one with the move itself flushed
/// (<see cref="DurableFiles"/>), so a crash or a power cut leaves the old or the new) and, while a write runs, the byte
/// backup beside it. Kept in memory too; read once at startup.
/// </summary>
internal sealed class FileJobStore
{
    /// <summary>The jobs' folder under the plugin's data folder.</summary>
    public const string FolderName = "jobs";

    /// <summary>A job's file in its folder.</summary>
    public const string JobFile = "job.json";

    /// <summary>How long an ended job is kept (its folder too), for the dialog and Diagnostics.</summary>
    public static readonly TimeSpan KeepFinished = TimeSpan.FromDays(30);

    private readonly ConcurrentDictionary<Guid, FileJob> _jobs = new();
    private readonly ILogger _logger;
    private readonly object _loadLock = new();
    private bool _loaded;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileJobStore"/> class.
    /// </summary>
    /// <param name="folder">The jobs' folder.</param>
    /// <param name="logger">The logger.</param>
    public FileJobStore(string folder, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(logger);
        Folder = folder;
        _logger = logger;
    }

    /// <summary>Gets the jobs' folder.</summary>
    public string Folder { get; }

    /// <summary>
    /// Gets a job's folder (its backup is there).
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <returns>The folder.</returns>
    public string FolderOf(Guid jobId) => Path.Combine(Folder, jobId.ToString("N", CultureInfo.InvariantCulture));

    /// <summary>
    /// Gets every job, read from the disk the first time.
    /// </summary>
    /// <returns>The jobs, oldest first.</returns>
    public IReadOnlyList<FileJob> All()
    {
        Load();
        return _jobs.Values.OrderBy(j => j.CreatedUtc).ThenBy(j => j.Id).ToList();
    }

    /// <summary>
    /// Gets a job.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <returns>The job, or null.</returns>
    public FileJob? Find(Guid jobId)
    {
        Load();
        return _jobs.TryGetValue(jobId, out var job) ? job : null;
    }

    /// <summary>
    /// Saves a job: its file first, then the memory.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <returns>The same job, saved.</returns>
    /// <exception cref="IOException">The file couldn't be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder or the file isn't writable.</exception>
    public FileJob Save(FileJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        Load();
        var folder = FolderOf(job.Id);
        if (!Directory.Exists(folder))
        {
            // A new folder's entry is in its parent: the parent is flushed too (the jobs folder's own parent the first
            // time).
            var first = !Directory.Exists(Folder);
            Directory.CreateDirectory(folder);
            if (first)
            {
                DurableFiles.FlushFolder(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder))));
            }

            DurableFiles.FlushFolder(Folder);
        }

        DurableFiles.Write(Path.Combine(folder, JobFile), JsonSerializer.SerializeToUtf8Bytes(job, JsonStoreFormat.Options));
        _jobs[job.Id] = job;
        return job;
    }

    /// <summary>
    /// Keeps a job's state in memory only, when its file can't be written (the disk full, the file locked): the job isn't
    /// left running in memory for ever; the state on the disk is put right at the next start.
    /// </summary>
    /// <param name="job">The job.</param>
    public void Remember(FileJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        Load();
        _jobs[job.Id] = job;
    }

    /// <summary>
    /// Removes the jobs that ended more than <see cref="KeepFinished"/> ago, with their folders; never a job that needs
    /// attention (its backup is the way back). Never throws.
    /// </summary>
    /// <param name="nowUtc">The time now.</param>
    /// <returns>How many were removed.</returns>
    public int Prune(DateTime nowUtc)
    {
        Load();
        var removed = 0;
        foreach (var job in _jobs.Values.Where(j => j.IsFinished && j.State != FileJobState.NeedsAttention && (j.FinishedUtc ?? j.CreatedUtc) < nowUtc - KeepFinished).ToList())
        {
            try
            {
                Directory.Delete(FolderOf(job.Id), recursive: true);
                _jobs.TryRemove(job.Id, out _);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Track Names couldn't remove the folder of file job {JobId}", job.Id.ToString("N", CultureInfo.InvariantCulture));
            }
        }

        return removed;
    }

    // Reads every job's file once; a file that can't be read is logged and left alone.
    private void Load()
    {
        if (_loaded)
        {
            return;
        }

        lock (_loadLock)
        {
            if (_loaded)
            {
                return;
            }

            if (Directory.Exists(Folder))
            {
                foreach (var folder in Directory.EnumerateDirectories(Folder))
                {
                    var file = Path.Combine(folder, JobFile);
                    try
                    {
                        if (!File.Exists(file))
                        {
                            continue;
                        }

                        var job = JsonSerializer.Deserialize<FileJob>(File.ReadAllBytes(file), JsonStoreFormat.Options);
                        if (job is not null && job.Id != Guid.Empty)
                        {
                            _jobs.TryAdd(job.Id, job);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                    {
                        _logger.LogWarning(ex, "Track Names couldn't read the file job {File}; it is left as it is", file);
                    }
                }
            }

            _loaded = true;
        }
    }
}
