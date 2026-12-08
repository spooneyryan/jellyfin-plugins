using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// Brings Track Names' own records up to date after a write into a file checked out, under the item's lock: the names
/// kept in Jellyfin (<c>overrides.json</c>) and the history.
/// </summary>
/// <remarks>
/// <para>The file now carries the name, so a name kept in Jellyfin for that track is let go, and the
/// item's record takes the file as it is now (its size, time and sample), with the other tracks' kept names as they were:
/// the write changed the file's size and time, and without that the next reading of the file would take it for another
/// file and check every kept name again.</para>
/// <para>An undo of a write that let a kept name go keeps it again (its file title is the one the undo writes back).
/// Every job's entry is recorded with the ids the job chose before (<see cref="FileJob.HistoryIds"/>), so recording again
/// after a restart doesn't record twice.</para>
/// </remarks>
internal sealed class FileWriteRecorder
{
    private readonly OverrideStore _store;
    private readonly StreamRows _rows;
    private readonly ItemLocks _locks;
    private readonly AuditLog _history;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileWriteRecorder"/> class.
    /// </summary>
    /// <param name="store">The names kept in Jellyfin.</param>
    /// <param name="rows">The stream rows.</param>
    /// <param name="locks">The items' locks.</param>
    /// <param name="history">The audit log.</param>
    public FileWriteRecorder(OverrideStore store, StreamRows rows, ItemLocks locks, AuditLog history)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(locks);
        ArgumentNullException.ThrowIfNull(history);
        _store = store;
        _rows = rows;
        _locks = locks;
        _history = history;
    }

    /// <summary>
    /// Records a write (or an undo) that checked out: the kept names let go or kept again, the item's file, and one
    /// history entry per track. Does nothing when its entries are recorded already.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="job">The job, with its <see cref="FileJob.HistoryIds"/> (one per track) and its
    /// <see cref="FileJob.FileAfter"/>.</param>
    /// <param name="recovered">Whether it is recorded at a startup, after an interruption.</param>
    /// <param name="cancellationToken">Stops waiting for the lock or the stores.</param>
    /// <returns>The entries.</returns>
    public Task<IReadOnlyList<HistoryEntry>> RecordAsync(Video item, FileJob job, bool recovered, CancellationToken cancellationToken)
        => RecordAsync(item, job, recovered, superseded: false, cancellationToken);

    /// <summary>
    /// Records a write (or an undo) that checked out; see <see cref="RecordAsync(Video, FileJob, bool, CancellationToken)"/>.
    /// A write <paramref name="superseded"/> (the file changed again before it was recorded, at a later start) gets its
    /// history entries only: the kept names and the item's file stay as the later change left them.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="job">The job.</param>
    /// <param name="recovered">Whether it is recorded at a startup, after an interruption.</param>
    /// <param name="superseded">Whether the file changed since the write.</param>
    /// <param name="cancellationToken">Stops waiting for the lock or the stores.</param>
    /// <returns>The entries.</returns>
    public async Task<IReadOnlyList<HistoryEntry>> RecordAsync(Video item, FileJob job, bool recovered, bool superseded, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(job);
        if (job.HistoryIds.Count != job.Tracks.Count)
        {
            throw new ArgumentException("A job records one entry per track.", nameof(job));
        }

        var recorded = job.HistoryIds.Select(_history.Find).ToList();
        if (recorded.All(e => e is not null))
        {
            return recorded.Select(e => e!).ToList();
        }

        using var held = await _locks.LockAsync(item.Id, cancellationToken).ConfigureAwait(false);
        var now = _store.Time.GetUtcNow().UtcDateTime;
        var tracks = TrackReader.FromStreams(item.Id, FileIdentity.FromItem(item), item.RunTimeTicks, item.Container, _rows.Read(item.Id), _store);
        var after = job.FileAfter ?? FileIdentity.FromItem(item);
        var entries = new List<HistoryEntry>();
        OverrideItemRecord? Changes(OverrideItemRecord? record)
        {
            entries.Clear();
            for (var i = 0; i < job.Tracks.Count; i++)
            {
                var change = job.Tracks[i];
                var let = superseded ? null : record?.Track(change.AudioPosition);
                var keep = superseded ? null : change.Keep is { } k ? k with { Fingerprint = k.Fingerprint with { FileTitle = change.Name } } : null;
                if (record is not null || keep is not null)
                {
                    record = (record ?? new OverrideItemRecord { Name = VersionNames.ItemName(item) }).WithTrack(change.AudioPosition, keep);
                }

                var track = change.AudioPosition <= tracks.Tracks.Count ? tracks.Tracks[change.AudioPosition - 1] : null;
                var fingerprint = track is null ? null : TrackFingerprint.Of(tracks, track) with { FileTitle = change.Name };
                entries.Add(Entry(item, job, change, job.HistoryIds[i], fingerprint, let, keep, after, recovered, superseded, now));
            }

            return record;
        }

        if (superseded)
        {
            _ = Changes(null);
        }
        else
        {
            await _store.UpdateAsync(
                document =>
                {
                    document.Items.TryGetValue(item.Id, out var record);
                    record = Changes(record);
                    return record is null ? document : document.WithItem(item.Id, record with { File = after, OrphanedUtc = null });
                },
                cancellationToken).ConfigureAwait(false);
        }

        await _history.UpdateAsync(
            d =>
            {
                var next = d.Append(entries.Where(e => d.Entries.All(x => x.Id != e.Id)).ToList());
                return job.UndoOf is { } undone && entries.Count > 0 ? next.MarkUndone(undone, entries[0].Id) : next;
            },
            cancellationToken).ConfigureAwait(false);
        return entries;
    }

    // A change written into the file: a rename (an undo is one too, with UndoOf), the name Jellyfin showed before and the
    // one it shows after, the kept name let go (Before) or kept again (After), and what the file had and has.
    private static HistoryEntry Entry(Video item, FileJob job, FileJobTrack change, Guid id, TrackFingerprint? fingerprint, OverrideTrackRecord? let, OverrideTrackRecord? keep, FileIdentity after, bool recovered, bool superseded, DateTime now)
    {
        var notes = new List<string>();
        if (let is not null && keep is null)
        {
            notes.Add("The name kept in Jellyfin (\"" + let.Name + "\") was let go: the file has the name now.");
        }

        if (keep is not null)
        {
            notes.Add("The name kept in Jellyfin before the write (\"" + keep.Name + "\") is kept again.");
        }

        if (recovered)
        {
            notes.Add("Jellyfin stopped during the write; it was checked and finished when Jellyfin started again.");
        }

        if (job.Mp4 is { NotKept.Count: > 0 } files)
        {
            notes.Add(FileJobRunner.NotKeptNote(files.NotKept));
        }

        if (job.Mp4 is { } mp4 && Mp4Check.EncoderNote(mp4.EncoderBefore, mp4.EncoderAfter) is { } encoder)
        {
            notes.Add(encoder);
        }

        if (superseded)
        {
            notes.Add("The file changed again before the write was recorded (a later write, or another program), so Jellyfin's records were left as the later change left them.");
        }

        return new HistoryEntry
        {
            Id = id,
            ChangedUtc = now,
            ChangedBy = job.RequestedBy,
            Source = HistorySources.Manual,
            Kind = HistoryKinds.Rename,
            Where = HistoryWhere.File,
            ItemId = item.Id,
            ItemName = VersionNames.ItemName(item),
            VersionName = VersionNames.Of(item.Path),
            Path = item.Path,
            AudioPosition = change.AudioPosition,
            OldName = change.ShownBefore,
            NewName = keep?.Name ?? change.Name,
            Detail = notes.Count == 0 ? null : string.Join(" ", notes),
            Fingerprint = fingerprint,
            Before = let,
            After = keep,
            UndoOf = job.UndoOf,
            FileWrite = new HistoryFileWrite
            {
                JobId = job.Id,
                Uid = change.Uid,
                OldFileName = change.OldName,
                NewFileName = change.Name,
                Kind = change.Kind,
                FlagBefore = change.FlagBefore,
                FlagAfter = MkvEdit.After(change.FlagBefore, change.Flag),
                FileBefore = job.FileBefore,
                FileAfter = after
            }
        };
    }
}
