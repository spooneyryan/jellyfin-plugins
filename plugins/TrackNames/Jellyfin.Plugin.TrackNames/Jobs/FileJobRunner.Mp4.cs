using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// The MP4 writer, on the same jobs, worker, states, history and recovery as the MKV writer: Jellyfin's ffmpeg copies
/// the file beside itself with the new names (<c>&lt;stem&gt;.tntmp-&lt;job&gt;.mp4</c>), once a read of the original shows a copy
/// can hold it as it is; the copy is checked against the original (its headers, then every packet read the same way as
/// the original's), then swapped in (<see cref="Mp4Swap"/>: the original renamed to
/// <c>&lt;stem&gt;.mp4.tnbak-&lt;job&gt;</c>, the copy to the file's name), checked there, and only then is <c>.tnbak</c> deleted.
/// </summary>
/// <remarks>
/// <para>The original is never written. Until the copy is checked under the file's name, the job can always go back:
/// a copy that fails or doesn't check out is deleted with the original untouched; a swap that fails, or whose file
/// doesn't check out, puts the original back under its name. From <see cref="FileJob.WriteChecked"/> on the job only
/// goes forward. A restart reads what the three names hold (by their fingerprints) and finishes or undoes the swap from
/// there (<see cref="RecoverMp4Async"/>).</para>
/// </remarks>
internal sealed partial class FileJobRunner
{
    /// <summary>Gets or sets a hook the MP4 steps call at their named points (the tests stop a job there, or kill the
    /// process: <c>reading</c>, <c>read</c> (the original's read), <c>writing-saved</c>, <c>copied</c>,
    /// <c>verifying-saved</c>, <c>checked</c>, <c>swapping-saved</c>, <c>swap:&lt;step&gt;</c>, <c>swapped</c>,
    /// <c>recording-saved</c>, <c>tidied</c>, <c>putback:&lt;step&gt;</c>).</summary>
    internal Action<string>? TestPoint { get; set; }

    /// <summary>
    /// Gets how far a running MP4 job's long step is.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <returns>The progress; null when the job isn't in a long step.</returns>
    public FileJobProgress? ProgressOf(Guid jobId) => _progress.TryGetValue(jobId, out var progress) ? progress : null;

    // A job's .tntmp and .tnbak, when it has any (an MP4 job from its Writing state on).
    private static bool HasMp4Files(FileJob job)
        => job.Mp4 is { } files && (File.Exists(files.TempPath) || File.Exists(files.BackupPath));

    private static string Size(long bytes)
        => bytes >= 1L << 30
            ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
            : (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    // Runs an MP4 job from its check on (its Checking state is saved).
    private async Task RunMp4Async(FileJob job, Video item, CancellationToken token)
    {
        try
        {
            var (checkedJob, ready) = await CheckMp4Async(job, item, token).ConfigureAwait(false);
            job = checkedJob;
            if (ready is null)
            {
                return;
            }

            // The watcher stays off the three names until Jellyfin's records have the new names too.
            using var quiet = _watcher.Open(ready.Path);
            using var quietTemp = _watcher.Open(ready.Temp);
            using var quietBackup = _watcher.Open(ready.Backup);
            job = await WriteMp4Async(job, ready, token).ConfigureAwait(false);
            if (job.State == FileJobState.Recording)
            {
                await FinishWrittenAsync(job, item, recovered: false, token).ConfigureAwait(false);
            }
        }
        finally
        {
            _progress.TryRemove(job.Id, out _);
        }
    }

    // The check before an MP4 write: everything checked again, ffprobe's reading of the file against Jellyfin's, the
    // refusals (a timecode track, a fragmented file, ...), each track's change worked out against the file now, then the
    // file read whole (a track read other than its index stores it is refused), and the guards once more.
    private async Task<(FileJob Job, Mp4Ready? Ready)> CheckMp4Async(FileJob job, Video item, CancellationToken token)
    {
        var path = item.Path!;
        var guards = await _check.CheckAsync(item, token).ConfigureAwait(false);
        if (!guards.Available)
        {
            return (Refuse(job, Refusals(guards)), null);
        }

        if (_mp4 is null || _mp4.Ffmpeg is null || _mp4.Ffprobe is null)
        {
            return (Refuse(job, FileRefusals.NoFfmpeg, "Jellyfin's ffmpeg and ffprobe aren't known (Dashboard, Playback, Transcoding). Nothing was changed."), null);
        }

        // The job's own names, which no other job and no other file of the folder has; any copy or backup name of the
        // file's already there is an earlier write's or another program's: never written over, nor deleted.
        var temp = Mp4Swap.TempOf(path, job.Id);
        var backup = Mp4Swap.BackupOf(path, job.Id);
        if (Mp4Swap.LeftoversOf(path) is { Count: > 0 } leftovers)
        {
            return (Refuse(job, FileRefusals.LeftoverFiles, "A file named " + Path.GetFileName(leftovers[0]) + " is in the file's folder already: Track Names writes its copy and the original under names like it. Look at it (an earlier write may have left it), move or delete it, then try again. Nothing was changed."), null);
        }

        // The file as it is before anything of it is read: the same again after the read through, before the copy and
        // before the swap, or the job is refused (what was checked isn't the file any more).
        Mp4Layout? layout;
        Mp4Inventory? inventory = null;
        Mp4Stamp stamp;
        try
        {
            stamp = Mp4Stamp.Of(path);
            layout = Mp4Layout.Read(path);
            if (layout is not null)
            {
                inventory = Mp4Inventory.Read(path, layout);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (Refuse(job, FileRefusals.ProbeFailed, "The file couldn't be read (" + ex.Message + "). Nothing was changed."), null);
        }

        var (probe, problem) = await _mp4.ProbeAsync(path, token).ConfigureAwait(false);
        if (probe is null)
        {
            return (Refuse(job, FileRefusals.ProbeFailed, problem + " Nothing was changed."), null);
        }

        if (Mp4Check.Refusals(probe, layout, inventory) is { Count: > 0 } refusals)
        {
            return (Refuse(job, refusals), null);
        }

        if (inventory is null)
        {
            return (Refuse(job, Mp4Check.Layout, "The file's index couldn't be read box by box (it is larger than 256 MB, or its boxes don't fit), so Track Names doesn't copy it. Nothing was changed."), null);
        }

        var rows = _rows.Read(item.Id);
        var tracks = TrackReader.FromStreams(item.Id, FileIdentity.FromItem(item), item.RunTimeTicks, item.Container, rows, _store);
        var fileTitles = tracks.Tracks.ToDictionary(t => t.AudioPosition, t => t.FileTitle);
        if (Mp4Check.Match(probe, rows, fileTitles) is { } differ)
        {
            return (Refuse(job, [differ]), null);
        }

        var audio = probe.Audio;
        var record = _store.Find(item.Id);
        var changes = new List<FileJobTrack>();
        var edits = new List<Mp4Edit>();
        foreach (var change in job.Tracks)
        {
            if (change.AudioPosition < 1 || change.AudioPosition > audio.Count)
            {
                return (Refuse(job, Mp4Check.TracksDiffer, Say($"The file has no audio track {change.AudioPosition}. Nothing was changed.")), null);
            }

            var stream = audio[change.AudioPosition - 1];
            if (job.Kind == FileJob.KindUndo && CheckUndoMp4(change, stream, record) is { } undoRefusal)
            {
                return (Refuse(job, [undoRefusal]), null);
            }

            // The commentary disposition is there or not (an MP4 kind box): a change that leaves it as it is is none.
            var before = stream.Comment;
            var after = Mp4Edit.After(before, change.Flag);
            var flag = after == before ? FlagChange.Keep : after ? FlagChange.Set : FlagChange.Clear;
            var shown = change.ShownBefore ?? (change.AudioPosition <= tracks.Tracks.Count ? tracks.Tracks[change.AudioPosition - 1].StoredTitle : null);
            changes.Add(change with { Uid = null, OldName = stream.FileName, FlagBefore = before, Flag = flag, ShownBefore = shown });
            if (!SameName(stream.FileName, change.Name) || flag != FlagChange.Keep)
            {
                edits.Add(new Mp4Edit(change.AudioPosition, Blank(change.Name), flag));
            }
        }

        job = Save(job with { Tracks = changes });
        if (edits.Count == 0)
        {
            return (Finish(job, FileJobState.Done, FileJobOutcomes.NoChange, "The file has those names already; nothing was written."), null);
        }

        // The original read whole, as the copy will be: what a copy can hold, and the counts its check compares.
        var size = stamp.Size;
        var (_, high) = Mp4Tools.Estimate(size, layout!.FastStart);
        var started = Stopwatch.StartNew();
        Report(job.Id, FileJobState.Checking, 0, started, high);
        _logger.LogInformation("Track Names is reading {Path} through before copying it (job {JobId}; {Size})", path, Id(job.Id), Size(size));
        TestPoint?.Invoke("reading");
        var (read, readProblem) = await _mp4.ReadPacketsAsync(path, size, p => Report(job.Id, FileJobState.Checking, p, started, high), token).ConfigureAwait(false);
        TestPoint?.Invoke("read");
        if (read is null)
        {
            return (Refuse(job, FileRefusals.ProbeFailed, readProblem!.TrimEnd('.') + ". Nothing was changed."), null);
        }

        if (ChangedSince(path, stamp) is { } changed)
        {
            return (Refuse(job, FileRefusals.FileChanged, changed + " Nothing was changed."), null);
        }

        if (Mp4Check.ReadRefusal(probe, read) is { } layoutRefusal)
        {
            _logger.LogInformation("Track Names doesn't copy {Path}: {Refusal} (job {JobId})", path, layoutRefusal.Text, Id(job.Id));
            return (Refuse(job, [layoutRefusal]), null);
        }

        Report(job.Id, FileJobState.Checking, null, null, high);

        // Right before the copy: the guards once more (playback, the file open elsewhere, links, read-only, space, ...).
        var again = await _check.CheckAsync(item, token).ConfigureAwait(false);
        if (!again.Available)
        {
            return (Refuse(job, Refusals(again)), null);
        }

        return (job, new Mp4Ready(path, temp, backup, size, layout.FastStart, probe, read, edits, inventory.Boxes, stamp));
    }

    // Whether the file is still as it was before it was read (its size, last write and fingerprint): null when it is,
    // else the refusal's first words.
    private string? ChangedSince(string path, Mp4Stamp stamp)
    {
        Mp4Stamp now;
        try
        {
            now = Mp4Stamp.Of(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "The file couldn't be read again after it was read through (" + ex.Message + "), so Track Names didn't go on.";
        }

        if (now == stamp)
        {
            return null;
        }

        _logger.LogWarning("Track Names found {Path} changed while it was being read ({Before} -> {After})", path, stamp, now);
        return "The file changed while it was being read (another program wrote to it), so Track Names didn't go on: try again once it is left alone.";
    }

    // An undo's own checks: the track has the name the write left, and Jellyfin keeps the name the write left (none,
    // or the one an undo kept again). An MP4 track has no UID: the track is the one at that position.
    private static FileRefusal? CheckUndoMp4(FileJobTrack change, Mp4Stream stream, OverrideItemRecord? record)
    {
        if (!SameName(stream.FileName, change.ExpectedName))
        {
            return new FileRefusal(FileRefusals.RenamedSince, Say($"Audio track {change.AudioPosition} is named \"{stream.FileName}\" in the file now, not \"{change.ExpectedName}\" as the write left it. Nothing was changed."));
        }

        var kept = record?.Track(change.AudioPosition)?.Name;
        return SameName(kept, change.KeptAfter)
            ? null
            : new FileRefusal(FileRefusals.RenamedSince, Say($"Audio track {change.AudioPosition} was renamed in Jellyfin since. Nothing was changed."));
    }

    // The write: the space checked again, the job's files saved (on the disk before ffmpeg starts), the copy, its check,
    // the swap and the check under the file's name; any failure before the copy is under the name deletes the copy, any
    // failure after puts the original back.
    private async Task<FileJob> WriteMp4Async(FileJob job, Mp4Ready ready, CancellationToken token)
    {
        var tools = _mp4!;
        var folder = Path.GetDirectoryName(ready.Path) ?? ready.Path;
        var needed = FileWriteCheck.SpaceNeeded(ready.Size);
        if (_check.FreeSpace(folder) is { } free && free < needed)
        {
            return Refuse(job, FileRefusals.NotEnoughSpace, "Writing a name copies the file: its drive needs " + Size(needed) + " free (the file's size, 1 % more and 1 GB to spare) and has " + Size(free) + ". Nothing was changed.");
        }

        Mp4JobFiles files;
        FileIdentity? before;
        try
        {
            files = new Mp4JobFiles
            {
                TempPath = ready.Temp,
                BackupPath = ready.Backup,
                Size = ready.Size,
                FastStart = ready.FastStart,
                OriginalFingerprint = Mp4Layout.Fingerprint(ready.Path) ?? throw new InvalidDataException("the file isn't laid out as an MP4"),
                Original = ready.Probe,
                OriginalBoxes = ready.Boxes,
                Attributes = Mp4Attributes.Of(ready.Path),
                EncoderBefore = ready.Probe.Tags.GetValueOrDefault("encoder")
            };
            before = FileIdentity.FromFileSystem(ready.Path) is { } identity ? identity with { Sample = FileSample.Of(ready.Path) } : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Refuse(job, FileRefusals.ProbeFailed, "The file couldn't be read before the copy (" + ex.Message + "). Nothing was changed.");
        }

        // Right before the copy: the file is the one read through.
        if (ChangedSince(ready.Path, ready.Stamp) is { } changedBefore)
        {
            return Refuse(job, FileRefusals.FileChanged, changedBefore + " Nothing was changed.");
        }

        try
        {
            job = Save(job with { State = FileJobState.Writing, Mp4 = files, FileBefore = before });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without its state on the disk a stop couldn't be put right: no copy.
            _logger.LogWarning(ex, "Track Names couldn't save the state of file job {JobId} before the copy; nothing was written", Id(job.Id));
            return Finish(job, FileJobState.Failed, FileJobOutcomes.Error, "The job's state couldn't be saved before the copy (" + ex.Message + "). Nothing was changed.");
        }

        TestPoint?.Invoke("writing-saved");
        var (low, high) = Mp4Tools.Estimate(ready.Size, ready.FastStart);
        _logger.LogInformation("Track Names is copying {Path} with new names (job {JobId}; {Size}, about {Low} to {High} s)", ready.Path, Id(job.Id), Size(ready.Size), low, high);
        string? problem;
        string? encoder = null;
        var started = Stopwatch.StartNew();
        try
        {
            Report(job.Id, FileJobState.Writing, 0, started, high);
            if (Path.Exists(ready.Temp))
            {
                // Taken since the check: never ffmpeg's to write over, nor ours to delete.
                return Refuse(job, FileRefusals.LeftoverFiles, "A file named " + Path.GetFileName(ready.Temp) + " appeared in the file's folder; nothing was written over it. Nothing was changed.");
            }

            var arguments = Mp4Edit.Arguments(ready.Path, ready.Temp, ready.Probe, ready.Edits, ready.FastStart);
            problem = await tools.CopyAsync(arguments, ready.Size, ready.FastStart, p => Report(job.Id, FileJobState.Writing, p, started, high), token).ConfigureAwait(false);
            if (problem is null)
            {
                TestPoint?.Invoke("copied");
                FlushToDisk(ready.Temp);
                job = SaveOrRemember(job with { State = FileJobState.Verifying });
                TestPoint?.Invoke("verifying-saved");
                (problem, encoder) = await CheckCopyAsync(job, ready, high, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            problem = "Jellyfin stopped during the copy";
        }
        catch (Exception ex)
        {
            problem = "the copy failed: " + ex.Message;
        }

        if (problem is not null)
        {
            return DropCopy(job, problem, recovered: false);
        }

        TestPoint?.Invoke("checked");
        try
        {
            files = files with { CopyFingerprint = Mp4Layout.Fingerprint(ready.Temp), CopySize = new FileInfo(ready.Temp).Length, EncoderAfter = encoder };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DropCopy(job, "the checked copy couldn't be read again (" + ex.Message + ")", recovered: false);
        }

        if (files.CopyFingerprint is null || string.Equals(files.CopyFingerprint, files.OriginalFingerprint, StringComparison.Ordinal))
        {
            return DropCopy(job, "the copy can't be told from the original", recovered: false);
        }

        // Right before the swap: the guards once more (a player may have opened the file during the copy).
        if (Item(job) is not { } item)
        {
            return DropCopy(job, "the item left the library, or its file moved, during the copy", recovered: false);
        }

        // The space is left out: the checked copy takes the room the check before the copy asked for. And the file is
        // still the one read through and copied (another program may have written to it during the copy).
        var again = await _check.CheckAsync(item, CancellationToken.None, space: false).ConfigureAwait(false);
        var changedDuring = ChangedSince(ready.Path, ready.Stamp);
        if (!again.Available || changedDuring is not null)
        {
            // The job keeps the copy's fingerprint, so a copy that can't be deleted now goes at the next start.
            job = job with { Mp4 = files };
            var end = DeleteTemp(job)
                ? " The checked copy was deleted."
                : " The checked copy couldn't be deleted now; it is left as " + Path.GetFileName(files.TempPath) + ", and Track Names deletes it at the next start.";
            var refusals = changedDuring is not null
                ? [new FileRefusal(FileRefusals.FileChanged, changedDuring + " Nothing was changed.")]
                : Refusals(again);
            return Refuse(job, refusals.Select(r => r with { Text = r.Text + end }).ToList());
        }

        try
        {
            job = Save(job with { State = FileJobState.Swapping, Mp4 = files });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DropCopy(job, "the job's state couldn't be saved before the swap (" + ex.Message + ")", recovered: false);
        }

        TestPoint?.Invoke("swapping-saved");
        Report(job.Id, FileJobState.Swapping, null, null, null);
        var swap = files.SwapFor(ready.Path);
        swap.RetryDelay = RestoreDelay;
        swap.BeforeStep = (step, _) => TestPoint?.Invoke("swap:" + step);
        var swapped = await swap.RunAsync(Mp4FileState.Copy, tidy: false, CancellationToken.None).ConfigureAwait(false);
        if (swapped.Ending != Mp4FileState.Copy)
        {
            return await PutBackMp4Async(job, "the copy couldn't be swapped in (" + (swapped.Problem ?? swapped.Scene.ToString()) + ")", RestoreRun.Now, null).ConfigureAwait(false);
        }

        TestPoint?.Invoke("swapped");
        var check = await CheckSwappedAsync(job, token).ConfigureAwait(false);
        if (check is not null)
        {
            return await PutBackMp4Async(job, check, RestoreRun.Now, null).ConfigureAwait(false);
        }

        // Saved before .tnbak goes: a stop between leaves a written job with a backup, which the recovery only deletes.
        var after = FileIdentity.FromFileSystem(ready.Path) is { } written ? written with { Sample = FileSample.Of(ready.Path) } : null;
        job = Save(job with
        {
            State = FileJobState.Recording,
            WriteChecked = true,
            FileAfter = after,
            Mp4 = files with { NotKept = swapped.NotKept },
            HistoryIds = job.Tracks.Select(_ => Guid.NewGuid()).ToList()
        });
        TestPoint?.Invoke("recording-saved");
        await TidyMp4Async(job).ConfigureAwait(false);
        TestPoint?.Invoke("tidied");
        if (swapped.NotKept.Count > 0)
        {
            _logger.LogWarning("Track Names' copy of {Path} couldn't keep {NotKept} of the original", ready.Path, string.Join(", ", swapped.NotKept));
        }

        _logger.LogInformation("Track Names wrote names into {Path} by a copy, checked it and swapped it in, in {Seconds} s (job {JobId})", ready.Path, (int)started.Elapsed.TotalSeconds, Id(job.Id));
        return job;
    }

    // The copy's check before the swap: its headers against the original's (Mp4Check.CompareCopy), then the copy read
    // whole, its packets and bytes against the original's read (Mp4Check.ComparePackets). The problem, null when it
    // checks out; and the copy's encoder tag.
    private async Task<(string? Problem, string? Encoder)> CheckCopyAsync(FileJob job, Mp4Ready ready, long estimate, CancellationToken token)
    {
        var tools = _mp4!;
        var (copy, problem) = await tools.ProbeAsync(ready.Temp, token).ConfigureAwait(false);
        if (copy is null)
        {
            return ("ffprobe couldn't read the copy: " + problem, null);
        }

        var encoder = copy.Tags.GetValueOrDefault("encoder");
        var expected = Expected(job);
        if (Mp4Check.CompareCopy(ready.Probe, copy, expected) is { } differs)
        {
            return ("the copy isn't the original with the new names: " + differs, encoder);
        }

        if (BoxesDiffer(ready.Boxes, ready.Temp) is { } lost)
        {
            return ("the copy isn't the original with the new names: " + lost, encoder);
        }

        var started = Stopwatch.StartNew();
        Report(job.Id, FileJobState.Verifying, 0, started, estimate);
        var (read, readProblem) = await tools.ReadPacketsAsync(ready.Temp, new FileInfo(ready.Temp).Length, p => Report(job.Id, FileJobState.Verifying, p, started, estimate), token).ConfigureAwait(false);
        if (read is null)
        {
            return (readProblem + " (the copy)", encoder);
        }

        return (Mp4Check.ComparePackets(ready.Read, read) is { } differs2 ? "the copy doesn't read as the original: " + differs2 : null, encoder);
    }

    // The check under the file's name after the swap: the fingerprint is the checked copy's, and ffprobe reads the new
    // names and dispositions there (the headers against the original's, as before the swap). Null when it checks out.
    private async Task<string?> CheckSwappedAsync(FileJob job, CancellationToken token)
    {
        var files = job.Mp4!;
        var path = job.Path!;
        try
        {
            if (!string.Equals(Mp4Layout.Fingerprint(path), files.CopyFingerprint, StringComparison.Ordinal))
            {
                return "the file under its name isn't the checked copy after the swap";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "the file under its name couldn't be read after the swap (" + ex.Message + ")";
        }

        if (files.Original is null || _mp4 is null)
        {
            return "the job doesn't say what the file was before the copy";
        }

        var (now, problem) = await _mp4.ProbeAsync(path, token).ConfigureAwait(false);
        if (now is null)
        {
            return "ffprobe couldn't read the file after the swap: " + problem;
        }

        if (Mp4Check.CompareCopy(files.Original, now, Expected(job)) is { } differs)
        {
            return "the file under its name doesn't check out after the swap: " + differs;
        }

        // A job saved before 0.12.16 has no boxes of the original: its copy was compared by its headers only.
        return files.OriginalBoxes.Count > 0 && BoxesDiffer(files.OriginalBoxes, path) is { } lost ? "the file under its name doesn't check out after the swap: " + lost : null;
    }

    // The original's boxes against a file's (Mp4Check.CompareBoxes): null when the file has them all.
    private static string? BoxesDiffer(IReadOnlyList<string> original, string path)
    {
        try
        {
            var layout = Mp4Layout.Read(path);
            var boxes = layout is null ? null : Mp4Inventory.Read(path, layout);
            return boxes is null ? "its boxes couldn't be read" : Mp4Check.CompareBoxes(original, boxes.Boxes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "its boxes couldn't be read (" + ex.Message + ")";
        }
    }

    // The names and dispositions the changed tracks must have, by audio position.
    private static Dictionary<int, (string? Name, bool Comment)> Expected(FileJob job)
        => job.Tracks.ToDictionary(t => t.AudioPosition, t => (Blank(t.Name), Mp4Edit.After(t.FlagBefore ?? false, t.Flag)));

    // A copy that failed or didn't check out, before the swap: the copy is deleted, the original was never touched. The
    // job ends Failed / Restored (the file is as it was), with a restored line in the history.
    private FileJob DropCopy(FileJob job, string problem, bool recovered)
    {
        var deleted = DeleteTemp(job, recovered ? StillWrittenWait : TimeSpan.Zero);
        var message = recovered
            ? "Jellyfin stopped during the copy (" + problem + "); at the next start the copy was " + (deleted ? "deleted" : "left as " + Path.GetFileName(job.Mp4?.TempPath)) + ". The file itself was never changed."
            : "The copy didn't check out (" + problem + "); it was " + (deleted ? "deleted" : "left as " + Path.GetFileName(job.Mp4?.TempPath) + " (it couldn't be deleted)") + ". The file itself was never changed.";
        _logger.LogWarning("Track Names' copy of {Path} didn't check out: {Problem}; the original is untouched (job {JobId})", job.Path, problem, Id(job.Id));
        job = Finish(job with { Recovered = job.Recovered || recovered }, FileJobState.Failed, FileJobOutcomes.Restored, message);
        RecordRestore(job, HistoryKinds.Restored, message, HistorySources.System, null);
        return job;
    }

    // Deletes the job's own copy (.tntmp), tried a few times, and for as long as asked (an ffmpeg that outlived the
    // server may still be writing it: Windows refuses the delete until it ends); whether it is gone.
    private bool DeleteTemp(FileJob job, TimeSpan patience = default)
    {
        if (job.Mp4?.TempPath is not { Length: > 0 } temp)
        {
            return true;
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Delete(temp);
                if (!File.Exists(temp))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Track Names couldn't delete {Temp} (try {Attempt})", temp, attempt);
            }

            if (attempt >= Mp4Swap.Tries && clock.Elapsed >= patience)
            {
                return false;
            }

            Thread.Sleep(RestoreDelay);
        }
    }

    // Puts the original back under the file's name (the MP4 restore): the swap run backwards, the copy and .tnbak
    // deleted once the original is under its name. Failed / Restored, else NeedsAttention with what is left kept. A
    // history line as RestoreAfterAsync's.
    private async Task<FileJob> PutBackMp4Async(FileJob job, string problem, RestoreRun run, Guid? by)
    {
        if (job.NamesInFile)
        {
            throw new InvalidOperationException("A write that checked out is never put back.");
        }

        var path = job.Path!;
        var again = run is RestoreRun.Retry or RestoreRun.Asked;
        if (!again)
        {
            job = SaveOrRemember(job with { State = FileJobState.Restoring, Recovered = job.Recovered || run == RestoreRun.Recovered });
        }

        if (job.Mp4 is not { } files || string.IsNullOrEmpty(files.OriginalFingerprint))
        {
            // Nothing was copied (the job saved no files): the original was never touched.
            var untouched = "The write was stopped before the copy (" + problem + "). Nothing was changed.";
            job = Finish(job, FileJobState.Failed, FileJobOutcomes.Restored, untouched);
            RecordRestore(job, HistoryKinds.Restored, untouched, run == RestoreRun.Asked ? HistorySources.Manual : HistorySources.System, by);
            return job;
        }

        Mp4SwapResult result;
        using (_watcher.Open(path))
        using (_watcher.Open(files.TempPath))
        using (_watcher.Open(files.BackupPath))
        {
            var swap = files.SwapFor(path);
            swap.RetryDelay = RestoreDelay;
            swap.BeforeStep = (step, _) => TestPoint?.Invoke("putback:" + step);
            result = await swap.RunAsync(Mp4FileState.Original, tidy: true, CancellationToken.None).ConfigureAwait(false);
            if (result.Ending == Mp4FileState.Original)
            {
                await ShowRestoredAsync(job, CancellationToken.None).ConfigureAwait(false);
            }
        }

        var source = run == RestoreRun.Asked ? HistorySources.Manual : HistorySources.System;
        if (result.Ending == Mp4FileState.Original)
        {
            var message = run switch
            {
                RestoreRun.Recovered => "Jellyfin stopped during the write (" + problem + "); at the next start the original was put back under its name and the copy deleted. Nothing was changed.",
                RestoreRun.Retry => "The original was put back under its name at a later start (the first try had failed). Nothing was changed.",
                RestoreRun.Asked => "The original was put back under its name, as an administrator asked. Nothing was changed.",
                _ => "The write didn't check out (" + problem + "); the original was put back under its name and the copy deleted. Nothing was changed."
            };
            _logger.LogWarning("Track Names put the original of {Path} back: {Problem} (job {JobId})", path, problem, Id(job.Id));
            job = Finish(job, FileJobState.Failed, FileJobOutcomes.Restored, message);
            RecordRestore(job, HistoryKinds.Restored, message, source, by);
            return job;
        }

        if (run == RestoreRun.Retry)
        {
            _logger.LogDebug("Track Names' new try at putting the original of {Path} back failed: {Failed}; the job still needs attention (job {JobId})", path, result.Problem, Id(job.Id));
            return job;
        }

        var why = result.Ending switch
        {
            Mp4FileState.Copy => "the original is gone, and the copy with the new names is under the file's name",
            Mp4FileState.Other => "the file under its name is neither the original nor the copy",
            _ => result.Problem ?? result.Scene.ToString()
        };
        var first = run == RestoreRun.Asked
            ? "Putting the original back was tried again and failed (" + why + ")."
            : "The write didn't check out (" + problem + "), and the original couldn't be put back under its name (" + why + ").";
        var kept = HasMp4Files(job);
        var stuck = first + (kept
            ? " The original and the copy are kept beside the file (" + Path.GetFileName(files.BackupPath) + ", " + Path.GetFileName(files.TempPath) + "); Track Names tries again at each start. No other write goes into the file until this is settled in Track Names' History tab."
            : " Check the file, then settle the job in Track Names' History tab.");
        _logger.LogError("Track Names couldn't put the original of {Path} back: {Problem}; {Why} (job {JobId})", path, problem, why, Id(job.Id));
        job = Finish(job, FileJobState.NeedsAttention, FileJobOutcomes.RestoreFailed, stuck);
        RecordRestore(job, HistoryKinds.RestoreFailed, stuck, source, by);
        return job;
    }

    // Removes .tnbak and .tntmp once the wanted file is under the name, never moving anything: the copy for a job whose
    // write checked out, the original for any other. Whether nothing of the job's is left.
    private async Task<bool> TidyMp4Async(FileJob job)
    {
        if (job.Mp4 is not { } files || job.Path is null || !HasMp4Files(job))
        {
            return true;
        }

        var swap = files.SwapFor(job.Path);
        swap.RetryDelay = RestoreDelay;
        var want = job.NamesInFile ? Mp4FileState.Copy : Mp4FileState.Original;
        var scene = swap.Look();
        if (scene.Name != want)
        {
            _logger.LogWarning("Track Names left {Backup} and {Temp} beside {Path}: the file under its name isn't the one the job left there ({Scene})", files.BackupPath, files.TempPath, job.Path, scene);
            return false;
        }

        var tidied = await swap.RunAsync(want, tidy: true, CancellationToken.None).ConfigureAwait(false);
        if (tidied.Ending != want || HasMp4Files(job))
        {
            _logger.LogWarning("Track Names couldn't remove {Backup} or {Temp} beside {Path}: {Problem}; it tries again at the next start", files.BackupPath, files.TempPath, job.Path, tidied.Problem);
            return false;
        }

        return true;
    }

    // An administrator's "Keep the file as it is now" for an MP4 job that needs attention and never checked out: the
    // file under the name stays (the service refuses when there is none), and the job's .tntmp and .tnbak go.
    private FileJob DiscardMp4(FileJob job, Guid? by)
    {
        var hadFiles = HasMp4Files(job);
        var message = hadFiles
            ? "An administrator kept the file as it is now; the original and the copy kept beside it (" + Path.GetFileName(job.Mp4!.BackupPath) + ", " + Path.GetFileName(job.Mp4.TempPath) + ") were deleted."
            : "An administrator kept the file as it is now (nothing was left beside it to put back).";
        job = Save(job with { State = FileJobState.Failed, Outcome = FileJobOutcomes.BackupDiscarded, Message = message, FinishedUtc = Now });
        DeleteMp4Files(job);
        _logger.LogWarning("Track Names discarded the original and the copy beside {Path}, as asked: the file stays as it is (job {JobId})", job.Path, Id(job.Id));
        RecordRestore(job, HistoryKinds.BackupDiscarded, message, HistorySources.Manual, by);
        return job;
    }

    // Deletes a job's .tntmp and .tnbak, only while a file is under the file's name (never the only file left), and
    // each only when its fingerprint is the original's or the checked copy's the job recorded (never another file
    // under the name).
    private void DeleteMp4Files(FileJob job)
    {
        if (job.Mp4 is not { } files || job.Path is null || !File.Exists(job.Path) || string.IsNullOrEmpty(files.OriginalFingerprint))
        {
            return;
        }

        var swap = files.SwapFor(job.Path);
        foreach (var path in new[] { files.TempPath, files.BackupPath })
        {
            var state = swap.Identify(path);
            if (state is not (Mp4FileState.Original or Mp4FileState.Copy))
            {
                if (state != Mp4FileState.Missing)
                {
                    _logger.LogWarning("Track Names left {Path} as it is: it isn't the original or the copy of job {JobId}", path, Id(job.Id));
                }

                continue;
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Track Names couldn't delete {Path}; it tries again at the next start", path);
            }
        }
    }

    // At a start: an ended MP4 job's .tntmp or .tnbak left beside the file (a stop between the end's save and the
    // deletes, a copy held open) goes, by fingerprint. Its names are its own (the job's id in them), so a later job on
    // the file doesn't keep them, unless it names the same files; only a job from before 0.12.16, whose names any job
    // could have given, leaves them once a later job is on the file.
    private async Task EndMp4FilesAsync(FileJob job)
    {
        var later = LaterJobOn(job);
        if (later is not null && (LegacyNames(job) || OwnedByOther(job) is not null))
        {
            _logger.LogInformation("Track Names left the files of the ended job {JobId} beside {Path} as they are: the later job {LaterId} is on the file", Id(job.Id), job.Path, Id(later.Id));
            return;
        }

        if (job.Outcome == FileJobOutcomes.BackupDiscarded)
        {
            DeleteMp4Files(job);
            return;
        }

        // A copy that was never checked (cut short, or one a stop or another program held when it was to be deleted)
        // has no fingerprint to match: under the job's own name (never one before 0.12.16, which any job could have
        // given) and with the original under the file's name, it is the job's and goes.
        if (job.Mp4 is { CopyFingerprint: null } files && job.Path is { } path && !job.NamesInFile
            && File.Exists(files.TempPath) && files.TempPath != Mp4Swap.TempOf(path)
            && files.SwapFor(path).Identify(path) == Mp4FileState.Original && DeleteTemp(job))
        {
            _logger.LogInformation("Track Names deleted the unchecked copy {Temp} the ended job {JobId} left beside {Path}", files.TempPath, Id(job.Id), path);
        }

        if (later is null)
        {
            await TidyMp4Async(job).ConfigureAwait(false);
        }
        else
        {
            // The file under the name may be the later job's: each of this job's files goes only by its fingerprint.
            DeleteMp4Files(job);
        }
    }

    // Whether a job's copy or backup has a name from before 0.12.16, the same for every job on the file.
    private static bool LegacyNames(FileJob job)
        => job.Mp4 is { } files && job.Path is { } path
            && (FileIdentity.SamePath(files.TempPath, Mp4Swap.TempOf(path)) || FileIdentity.SamePath(files.BackupPath, Mp4Swap.BackupOf(path)));

    // Another job that names one of this job's files as its own, when there is one.
    private FileJob? OwnedByOther(FileJob job)
    {
        if (job.Mp4 is not { } files)
        {
            return null;
        }

        bool Mine(string? name) => !string.IsNullOrEmpty(name) && (FileIdentity.SamePath(name, files.TempPath) || FileIdentity.SamePath(name, files.BackupPath));
        return _jobs.All().FirstOrDefault(j => j.Id != job.Id && j.Mp4 is { } other && (Mine(other.TempPath) || Mine(other.BackupPath)));
    }

    // A job on the same file asked for after this one, when there is one.
    private FileJob? LaterJobOn(FileJob job)
        => _jobs.All().FirstOrDefault(j => j.Id != job.Id && FileIdentity.SamePath(j.Path, job.Path) && (j.CreatedUtc > job.CreatedUtc || (j.CreatedUtc == job.CreatedUtc && j.StartedUtc > job.StartedUtc)));

    // Puts right an MP4 job a stop interrupted (see RecoverAsync): before the swap the copy is deleted; during it the
    // swap is finished when the checked copy is under the name already and checks out there, else undone; after it the
    // write is finished.
    private async Task RecoverMp4Async(FileJob job, CancellationToken token)
    {
        switch (job.State)
        {
            case FileJobState.Queued:
            case FileJobState.Checking:
                Finish(job with { Recovered = true }, FileJobState.Failed, FileJobOutcomes.Interrupted, "Jellyfin stopped before the write started; nothing was changed. Ask again.");
                return;
            case FileJobState.Writing:
            case FileJobState.Verifying:
                await RecoverCopyAsync(job).ConfigureAwait(false);
                return;
            case FileJobState.Swapping:
                await RecoverSwapAsync(job, token).ConfigureAwait(false);
                return;
            case FileJobState.Restoring:
                await PutBackMp4Async(job, "Jellyfin stopped while the original was put back", RestoreRun.Recovered, null).ConfigureAwait(false);
                return;
            case FileJobState.Recording:
            case FileJobState.Refreshing:
            case FileJobState.NeedsAttention when job.NamesInFile:
                await FinishMp4RecoveredAsync(job, token).ConfigureAwait(false);
                return;
            case FileJobState.NeedsAttention when HasMp4Files(job):
                await PutBackMp4Async(job, "an earlier try had failed", RestoreRun.Retry, null).ConfigureAwait(false);
                return;
            default:
                return;
        }
    }

    // Stopped during the copy or its check: the copy wasn't checked, so it goes; the original was never touched. When
    // the file under the name isn't the original any more (another program), nothing is deleted and the job needs
    // attention.
    private Task RecoverCopyAsync(FileJob job)
    {
        if (job.Mp4 is not { } files || job.Path is null)
        {
            Finish(job with { Recovered = true }, FileJobState.Failed, FileJobOutcomes.Interrupted, "Jellyfin stopped before the copy started; nothing was changed. Ask again.");
            return Task.CompletedTask;
        }

        var swap = files.SwapFor(job.Path);
        if (swap.Identify(job.Path) == Mp4FileState.Original)
        {
            DropCopy(job, job.State == FileJobState.Writing ? "the copy was cut short" : "the copy's check was cut short", recovered: true);
            return Task.CompletedTask;
        }

        var message = "Jellyfin stopped during the copy, and at the next start the file under its name wasn't the original any more (" + swap.Look() + "). Nothing was deleted; check the file, then settle the job in Track Names' History tab.";
        _logger.LogError("Track Names found {Path} changed after an interrupted copy; nothing was deleted (job {JobId})", job.Path, Id(job.Id));
        job = Finish(job with { Recovered = true }, FileJobState.NeedsAttention, FileJobOutcomes.RestoreFailed, message);
        RecordRestore(job, HistoryKinds.RestoreFailed, message, HistorySources.System, null);
        return Task.CompletedTask;
    }

    // Stopped during the swap: the checked copy under the name already (the swap's renames done) is checked there and
    // kept; anything else puts the original back.
    private async Task RecoverSwapAsync(FileJob job, CancellationToken token)
    {
        var files = job.Mp4!;
        var swap = files.SwapFor(job.Path!);
        if (swap.Identify(job.Path!) == Mp4FileState.Copy && await CheckSwappedAsync(job, token).ConfigureAwait(false) is null)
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
            _logger.LogInformation("Track Names found the interrupted swap of {Path} done and checked; it is recorded now (job {JobId})", path, Id(job.Id));
            await FinishMp4RecoveredAsync(job, token).ConfigureAwait(false);
            return;
        }

        await PutBackMp4Async(job, "Jellyfin stopped during the swap", RestoreRun.Recovered, null).ConfigureAwait(false);
    }

    // A write that checked out under the file's name: the swap finished if a stop (or a power cut that lost the renames)
    // left it half done, .tnbak and .tntmp removed once the copy is under the name, then the write recorded as for MKV.
    private async Task FinishMp4RecoveredAsync(FileJob job, CancellationToken token)
    {
        if (job.Mp4 is { } files && job.Path is not null && HasMp4Files(job))
        {
            var swap = files.SwapFor(job.Path);
            swap.RetryDelay = RestoreDelay;
            Mp4SwapResult result;
            using (_watcher.Open(job.Path))
            using (_watcher.Open(files.TempPath))
            using (_watcher.Open(files.BackupPath))
            {
                result = await swap.RunAsync(Mp4FileState.Copy, tidy: true, CancellationToken.None).ConfigureAwait(false);
            }

            if (result.Ending is null)
            {
                var message = "The names were written and checked, but at the next start the copy couldn't be put under the file's name, or the original and the copy couldn't be removed beside it (" + result.Problem + "). Track Names tries again at each start; " + WrittenNotRecordedEnd;
                _logger.LogWarning("Track Names couldn't finish the swap of {Path}: {Problem} (job {JobId})", job.Path, result.Problem, Id(job.Id));
                if (job.State != FileJobState.NeedsAttention || !string.Equals(job.Message, message, StringComparison.Ordinal))
                {
                    Finish(job, FileJobState.NeedsAttention, FileJobOutcomes.Error, message);
                }

                return;
            }
        }

        await FinishRecoveredAsync(job, token).ConfigureAwait(false);
    }

    // Whether an MP4 file is still as the job wrote it: its size and time against FileAfter, then its fingerprint
    // against the checked copy's. Null when it is.
    private static string? Mp4ChangedSince(FileJob job, FileIdentity now)
    {
        if (job.FileAfter is { } after && FileIdentity.Compare(after, now) == FileIdentityMatch.Changed)
        {
            return "its size or time isn't the write's";
        }

        try
        {
            return job.Mp4?.CopyFingerprint is { } copy && !string.Equals(Mp4Layout.Fingerprint(job.Path!), copy, StringComparison.Ordinal)
                ? "it isn't the copy the write checked"
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "it can't be read (" + ex.Message + ")";
        }
    }

    // A job that failed unexpectedly (an exception out of the MP4 steps): before the swap the copy goes; during or after
    // a failed swap the original is put back; a write that checked out needs its recording.
    private async Task EndMp4AfterErrorAsync(FileJob job, Exception error)
    {
        if (job.NamesInFile)
        {
            Finish(job, FileJobState.NeedsAttention, FileJobOutcomes.Error, WrittenNotRecorded(error.Message));
            return;
        }

        switch (job.State)
        {
            case FileJobState.Writing:
            case FileJobState.Verifying:
                DropCopy(job, "Track Names failed during the copy: " + error.Message, recovered: false);
                return;
            case FileJobState.Swapping:
            case FileJobState.Restoring:
                await PutBackMp4Async(job, "Track Names failed during the swap: " + error.Message, RestoreRun.Now, null).ConfigureAwait(false);
                return;
            default:
                Finish(job, FileJobState.Failed, FileJobOutcomes.Error, "The job failed (" + error.Message + "). Nothing was changed.");
                return;
        }
    }

    // A copy's data on the disk before it is checked and swapped in: a power cut after the swap must not leave the
    // file's name on blocks never written. Best effort (the swap's own flush follows).
    private void FlushToDisk(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.None);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Track Names couldn't flush {Path} to the disk", path);
        }
    }

    // A long step's progress: the share done, and the time left from the pace so far.
    private void Report(Guid jobId, FileJobState state, double? share, Stopwatch? started, long? estimate)
    {
        int? percent = share is { } s ? (int)Math.Clamp(Math.Floor(s * 100), 0, 100) : null;
        int? remaining = null;
        if (share is { } done && done >= 0.02 && started is not null)
        {
            remaining = (int)Math.Ceiling(started.Elapsed.TotalSeconds * (1 - done) / done);
        }

        _progress[jobId] = new FileJobProgress(state, percent, remaining, estimate);
    }

    /// <summary>An MP4 job ready to copy: the file, the copy's and backup's names, its size and layout, ffprobe's reading
    /// of it, ffmpeg's read of it whole, and the changes.</summary>
    private sealed record Mp4Ready(string Path, string Temp, string Backup, long Size, bool FastStart, Mp4Probe Probe, IReadOnlyList<Mp4PacketRead> Read, IReadOnlyList<Mp4Edit> Edits, IReadOnlyList<string> Boxes, Mp4Stamp Stamp);

    // A file as it is: its size, its last write and the fingerprint of its index and ends (Mp4Layout.Fingerprint).
    private sealed record Mp4Stamp(long Size, DateTime Written, string? Fingerprint)
    {
        public static Mp4Stamp Of(string path)
        {
            var info = new FileInfo(path);
            return new Mp4Stamp(info.Length, info.LastWriteTimeUtc, Mp4Layout.Fingerprint(path));
        }
    }
}
