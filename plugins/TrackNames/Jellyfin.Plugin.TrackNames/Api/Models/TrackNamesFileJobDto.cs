using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// A file job: one write of names into one item's file, or the undo of one.
/// </summary>
public sealed class TrackNamesFileJobDto
{
    /// <summary>
    /// Gets or sets the job's id.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets what it does: <c>write</c> or <c>undo</c>.
    /// </summary>
    public string Kind { get; set; } = "write";

    /// <summary>
    /// Gets or sets the file's container: <c>mkv</c>, <c>mp4</c> or <c>m4v</c>. An MP4 or M4V file is written by a copy
    /// beside it, checked, then swapped in.
    /// </summary>
    public string Container { get; set; } = "mkv";

    /// <summary>
    /// Gets or sets the item (one version).
    /// </summary>
    public Guid ItemId { get; set; }

    /// <summary>
    /// Gets or sets the item's name.
    /// </summary>
    public string? ItemName { get; set; }

    /// <summary>
    /// Gets or sets the file.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>
    /// Gets or sets where it is: <c>Queued</c>, <c>Checking</c>, <c>Writing</c> (for an MP4: the copy),
    /// <c>Verifying</c>, <c>Swapping</c> (MP4 only: the copy put under the file's name), <c>Restoring</c>,
    /// <c>Recording</c>, <c>Refreshing</c>, <c>Done</c>, <c>Failed</c> or <c>NeedsAttention</c>.
    /// </summary>
    public string State { get; set; } = "Queued";

    /// <summary>
    /// Gets or sets a value indicating whether it has ended.
    /// </summary>
    public bool Finished { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the names are in the file (written and checked; also for a job that
    /// needs attention because the write couldn't be recorded, which is never put back).
    /// </summary>
    public bool Written { get; set; }

    /// <summary>
    /// Gets or sets how it ended: <c>Written</c>, <c>WrittenNotShownYet</c>, <c>NoChange</c>, <c>Refused</c>,
    /// <c>Restored</c>, <c>RestoreFailed</c>, <c>Interrupted</c>, <c>Error</c>, <c>BackupDiscarded</c> or
    /// <c>Superseded</c> (written, but the file changed again before the write was recorded); null while it runs.
    /// </summary>
    public string? Outcome { get; set; }

    /// <summary>
    /// Gets or sets what happened, in words.
    /// </summary>
    public string? Message { get; set; }

    /// <summary>
    /// Gets or sets why it was refused, when it was.
    /// </summary>
    public IReadOnlyList<TrackNamesFileRefusalDto> Refusals { get; set; } = [];

    /// <summary>
    /// Gets or sets the tracks' changes.
    /// </summary>
    public IReadOnlyList<TrackNamesFileJobTrackDto> Tracks { get; set; } = [];

    /// <summary>
    /// Gets or sets when it was asked for.
    /// </summary>
    public DateTime CreatedUtc { get; set; }

    /// <summary>
    /// Gets or sets when it started.
    /// </summary>
    public DateTime? StartedUtc { get; set; }

    /// <summary>
    /// Gets or sets when it ended.
    /// </summary>
    public DateTime? FinishedUtc { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether it was finished or put right at a startup after Jellyfin stopped during it.
    /// </summary>
    public bool Recovered { get; set; }

    /// <summary>
    /// Gets or sets the history entry an undo takes back.
    /// </summary>
    public Guid? UndoOf { get; set; }

    /// <summary>
    /// Gets or sets the history entries it recorded.
    /// </summary>
    public IReadOnlyList<Guid> HistoryIds { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether the job keeps the backup taken before its write to put back: a job that
    /// needs attention whose file couldn't be put back (never one whose write checked out). No other write goes into the
    /// file until the backup is put back or discarded (<c>POST /TrackNames/Jobs/{jobId}/Restore</c> or
    /// <c>/Keep</c>).
    /// </summary>
    public bool BackupKept { get; set; }

    /// <summary>
    /// Gets or sets how far the running step is, 0 to 100: an MP4's read of the original (<c>Checking</c>), its copy
    /// (<c>Writing</c>) or the copy's read (<c>Verifying</c>); null otherwise.
    /// </summary>
    public int? Percent { get; set; }

    /// <summary>
    /// Gets or sets how many seconds the running step should still take, from its pace so far; null when not known.
    /// </summary>
    public int? RemainingSeconds { get; set; }

    /// <summary>
    /// Gets or sets how long an MP4 write should take at most, in seconds, from the file's size; null for an MKV.
    /// </summary>
    public long? EstimatedSeconds { get; set; }
}
