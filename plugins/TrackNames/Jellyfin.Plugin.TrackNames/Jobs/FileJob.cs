using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// One write of names into one item's file (Part 2), or the undo of one: kept in
/// <c>data/tracknames/jobs/&lt;id&gt;/job.json</c>, with the byte backup beside it while the write runs, so a restart
/// finds an interrupted write and puts the file right (<see cref="FileJobRunner.RecoverAsync"/>).
/// </summary>
internal sealed record FileJob
{
    /// <summary>A write of new names.</summary>
    public const string KindWrite = "write";

    /// <summary>An undo of an earlier write (<see cref="UndoOf"/>).</summary>
    public const string KindUndo = "undo";

    /// <summary>Gets the job's id (its folder's name).</summary>
    public Guid Id { get; init; }

    /// <summary>Gets what the job does: <see cref="KindWrite"/> or <see cref="KindUndo"/>.</summary>
    public string Kind { get; init; } = KindWrite;

    /// <summary>Gets the item (one version).</summary>
    public Guid ItemId { get; init; }

    /// <summary>Gets the item's name when the job was made.</summary>
    public string? ItemName { get; init; }

    /// <summary>Gets the file's path when the job was made.</summary>
    public string? Path { get; init; }

    /// <summary>Gets the container (<c>mkv</c>, <c>mp4</c> or <c>m4v</c>).</summary>
    public string Container { get; init; } = FileContainers.Mkv;

    /// <summary>Gets the tracks' changes.</summary>
    public IReadOnlyList<FileJobTrack> Tracks { get; init; } = [];

    /// <summary>Gets the administrator who asked for it; null for an API key.</summary>
    public Guid? RequestedBy { get; init; }

    /// <summary>Gets when it was asked for.</summary>
    public DateTime CreatedUtc { get; init; }

    /// <summary>Gets when it started to run.</summary>
    public DateTime? StartedUtc { get; init; }

    /// <summary>Gets when it ended.</summary>
    public DateTime? FinishedUtc { get; init; }

    /// <summary>Gets where it is.</summary>
    public FileJobState State { get; init; } = FileJobState.Queued;

    /// <summary>Gets how it ended (<see cref="FileJobOutcomes"/>); null while it runs.</summary>
    public string? Outcome { get; init; }

    /// <summary>Gets what happened, for the user.</summary>
    public string? Message { get; init; }

    /// <summary>Gets why it was refused, when it was.</summary>
    public IReadOnlyList<FileRefusal> Refusals { get; init; } = [];

    /// <summary>Gets the byte backup, once taken (from the <see cref="FileJobState.Writing"/> state on).</summary>
    public MkvBackupInfo? Backup { get; init; }

    /// <summary>Gets the file's tracks as <c>mkvmerge -J</c> read them right before the write: the check after a restart
    /// compares the file with them as the check after the write does.</summary>
    public MkvTrackList? TracksBefore { get; init; }

    /// <summary>Gets the file's streams as ffprobe read them right before the write.</summary>
    public ProbedStreams? StreamsBefore { get; init; }

    /// <summary>Gets an MP4 job's files: the copy, the backup and their fingerprints (from the
    /// <see cref="FileJobState.Writing"/> state on).</summary>
    public Mp4JobFiles? Mp4 { get; init; }

    /// <summary>Gets the file before the write.</summary>
    public FileIdentity? FileBefore { get; init; }

    /// <summary>Gets the file after the write, once it checked out.</summary>
    public FileIdentity? FileAfter { get; init; }

    /// <summary>Gets a value indicating whether the write checked out (saved with the <c>Recording</c> state): the file
    /// has the names, so the job is finished by recording the write and its backup, if one is left, only deleted.</summary>
    public bool WriteChecked { get; init; }

    /// <summary>Gets the history entry an undo takes back.</summary>
    public Guid? UndoOf { get; init; }

    /// <summary>Gets the history entries the job recorded.</summary>
    public IReadOnlyList<Guid> HistoryIds { get; init; } = [];

    /// <summary>Gets a value indicating whether the job was finished or put right at a startup after an interruption.</summary>
    public bool Recovered { get; init; }

    /// <summary>Gets fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }

    /// <summary>Gets a value indicating whether the job writes an MP4 or M4V file (by a copy and a swap).</summary>
    [JsonIgnore]
    public bool IsMp4 => Container is FileContainers.Mp4 or FileContainers.M4V;

    /// <summary>Gets a value indicating whether the job has ended.</summary>
    [JsonIgnore]
    public bool IsFinished => State is FileJobState.Done or FileJobState.Failed or FileJobState.NeedsAttention;

    /// <summary>Gets a value indicating whether the file was written and checked (a refresh may still run).</summary>
    [JsonIgnore]
    public bool IsWritten => State is FileJobState.Recording or FileJobState.Refreshing
        || (State == FileJobState.Done && Outcome is FileJobOutcomes.Written or FileJobOutcomes.WrittenNotShownYet or FileJobOutcomes.Superseded);

    /// <summary>Gets a value indicating whether the job's write checked out, so the file has its names (also for a job
    /// that needs attention because the write couldn't be recorded, and for a job saved by an older version, which had
    /// only <see cref="FileAfter"/>): such a job is never put back.</summary>
    [JsonIgnore]
    public bool NamesInFile => WriteChecked || FileAfter is not null || IsWritten;
}
