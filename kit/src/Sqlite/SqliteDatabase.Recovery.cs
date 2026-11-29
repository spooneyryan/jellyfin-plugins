using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kit.Sqlite;

internal sealed partial class SqliteDatabase
{
    // RestoreCore, with a corruption it hits in the live database (damage no check before could read) handed back for
    // MarkCorrupt outside the gate.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int? RestoreCoreNotingDamage(StoreSnapshot snapshot, int version, out string? damage, out Exception? error)
    {
        damage = null;
        error = null;
        try
        {
            return RestoreCore(snapshot, version);
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            damage = DescribeSqliteError(ex);
            error = ex;
            return null;
        }
    }

    // The logical restore (healthy database), under the writer lock and the gate held alone. Returns the version the
    // snapshot was upgraded from, or null.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int? RestoreCore(StoreSnapshot snapshot, int version)
    {
        ClearPools();
        using (var source = OpenConnection(FileConnectionString(snapshot.Path, readOnly: true), null))
        using (var live = OpenConnection(UnpooledConnectionString(), WritablePragmas))
        {
            source.BackupDatabase(live);
            var mode = Convert.ToString(Scalar(live, null, "PRAGMA journal_mode;"), CultureInfo.InvariantCulture);
            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                Scalar(live, null, "PRAGMA journal_mode=WAL;");
            }
        }

        if (version >= CurrentVersion)
        {
            ReplaceState(version, null);
            return null;
        }

        string? failure;
        try
        {
            failure = Migrate(version);
        }
        catch (RetryLaterException ex)
        {
            // The snapshot is in place at its older schema; the next use opens and upgrades it as a start does.
            lock (_openLock)
            {
                _state = null;
            }

            throw new PluginException(PluginErrorKind.Unavailable, ex.PublicMessage ?? SqliteMessages.Busy, ex);
        }

        if (failure is not null)
        {
            lock (_openLock)
            {
                _state = new OpenState(SqliteDatabaseStatus.ReadOnlyMigrationFailed, version, version, null, failure, false);
            }

            return null;
        }

        ReplaceState(version, version);
        return version;
    }

    private void ReplaceState(int loadedVersion, int? migratedFrom)
    {
        lock (_openLock)
        {
            _state = new OpenState(
                migratedFrom is null ? SqliteDatabaseStatus.Ok : SqliteDatabaseStatus.Migrated,
                loadedVersion,
                CurrentVersion,
                migratedFrom,
                migratedFrom is null ? null : string.Create(CultureInfo.InvariantCulture, $"The restored snapshot was upgraded from schema {migratedFrom} to {CurrentVersion}."),
                false);
        }
    }

    // The corruption restore of a damaged (or missing) database found while the server runs, or an admin's start empty;
    // under the writer lock, the gate held alone. Nothing passes and no start empty: nothing moved, 409. A later step that
    // fails once the database was moved aside: everything put back as it was, and the answer says so.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqliteRecoveryResult RecoverAtRuntime(string reason, StoreSnapshot? snapshot, bool startEmpty, bool damaged)
    {
        (SqliteRecoveryResult Recovery, OpenState State)? done;
        IReadOnlyList<string> tried;
        try
        {
            done = Recover(reason, snapshot, null, startEmpty, damaged, out tried);
        }
        catch (RetryLaterException ex)
        {
            _logger.LogWarning("Did not restore {File}: {Reason}", FilePath, ex.Message);
            throw new PluginException(PluginErrorKind.Unavailable, ex.PublicMessage ?? SqliteMessages.SnapshotUnavailable, ex);
        }
        catch (RecoveryFailedException ex)
        {
            if (ex.Stuck.Count > 0)
            {
                // What was moved aside is in its quarantine folder: nothing reads or creates the file at that path until an
                // admin's recovery or a restart.
                var message = SqliteMessages.RecoveryNotPutBack(ex.Failure, ex.Folder!);
                lock (_openLock)
                {
                    _state = new OpenState(SqliteDatabaseStatus.ReadOnlyCorrupt, null, null, null, message, true, StuckProblem(reason, ex.Folder!), Missing: true);
                }

                throw new PluginException(PluginErrorKind.Unavailable, message, ex);
            }

            if (damaged)
            {
                HoldCorruptGuard();
            }

            throw new PluginException(ex.Kind, SqliteMessages.RecoveryPutBack(ex.Failure, ex.Moved > 0), ex);
        }
        catch (IOException ex)
        {
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.MoveAsideFailed(damaged), ex);
        }

        if (done is not { } restored)
        {
            _logger.LogError("Did not restore {File}: no snapshot passed its integrity check (tried: {Tried}); nothing was changed", FilePath, tried.Count == 0 ? "none" : string.Join(", ", tried));
            throw PluginException.Conflict(SqliteMessages.NoSnapshotPassed);
        }

        lock (_openLock)
        {
            _state = restored.State;
        }

        return restored.Recovery;
    }

    // Picks and checks the snapshot (none when startEmpty: a new empty database, prepared the same way), moves the
    // database with its sidecars into a quarantine folder, puts the checked copy (or the new database) in its place and
    // opens it again (checked, upgraded, or given its schema). Returns null, with nothing moved, when no snapshot
    // passes; a snapshot that can't be read just then throws RetryLaterException, nothing moved; a move aside that
    // fails puts back what it moved and throws IOException. Once the database was moved aside, a later step that fails
    // (the rename, the open, the check in place, the upgrade, the new database's schema, the journal) puts everything
    // back as it was (PutBack) and throws RecoveryFailedException, which says what failed and, if a file couldn't be
    // moved back, where it is (as for the JSON store). Every step is on the disk before it is taken
    // (RecoveryJournalPath): the journal with the files to move before the first move, the kept snapshots and then the
    // identity of what takes the database's place before the rename, so a server stopped at any point leaves what the
    // next open needs to put everything back. The journal goes once the open succeeded, before the new state is
    // published, and only then is the recovery done. orphans: sidecars without their database that the open moved aside
    // first, named in the result when nothing else was moved.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (SqliteRecoveryResult Recovery, OpenState State)? Recover(string reason, StoreSnapshot? named, IReadOnlySet<string>? foundBeforeCheck, bool startEmpty, bool damaged, out IReadOnlyList<string> tried, (string Folder, IReadOnlyList<string> Files)? orphans = null)
    {
        var utc = UtcNow();
        ClearPoolsKeepingFiles();
        if (foundBeforeCheck is not null)
        {
            DeleteSidecarsOfTheCheck(foundBeforeCheck);
        }

        var temp = FilePath + RestoreTempSuffix;
        var skipped = new List<string>();

        // For the banners: each name, with why when it was passed over without being read (no permission).
        var passedOver = new List<string>();
        tried = passedOver;
        StoreSnapshot? chosen = null;
        if (!startEmpty)
        {
            var candidates = named is not null ? [named] : RecoveryCandidates();
            string? lastDetail = null;
            foreach (var candidate in candidates)
            {
                var outcome = PrepareRestoreCopy(candidate, temp, out var detail);
                if (outcome == RestoreCopy.Ready)
                {
                    chosen = candidate;
                    break;
                }

                if (outcome == RestoreCopy.Unreadable)
                {
                    // Never a reason to fall back to an older snapshot, or to nothing: try again later.
                    throw new RetryLaterException("The snapshot " + candidate.Name + " couldn't be read just now (" + detail + "), so " + FilePath + " was left as it is; it is tried again")
                    {
                        PublicMessage = SqliteMessages.SnapshotInUse(candidate.Name)
                    };
                }

                skipped.Add(candidate.Name);
                passedOver.Add(detail is null ? candidate.Name : candidate.Name + " (" + detail + ")");
                lastDetail = detail;
            }

            if (chosen is null)
            {
                if (named is not null)
                {
                    throw PluginException.Conflict(lastDetail == NoPermission
                        ? "The snapshot " + named.Name + " can't be restored: the server has " + NoPermission + ", so nothing was changed."
                        : "The snapshot " + named.Name + " failed its integrity check or is from a newer plugin version, so nothing was changed.");
                }

                return null;
            }

            _snapshotInUseLogged = null;
        }
        else
        {
            try
            {
                PrepareEmptyDatabase(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                TryDeleteWithSidecars(temp);
                _logger.LogError(ex, "Did not start {File} empty: the new database couldn't be made beside it; nothing was moved", FilePath);
                throw new RecoveryFailedException("The new empty database couldn't be created", PluginErrorKind.Unavailable, null, 0, [], ex);
            }
        }

        var why = startEmpty ? "an admin chose to start empty" : damaged ? "it failed its integrity check" : "a snapshot of the data was restored in its place";
        var undo = CaptureForPutBack();
        var journal = new SqliteRecoveryJournalEntry(null, [], SqliteRecoveryJournal.Quarantining, utc, damaged, reason, chosen?.Name, null, null, EarlierJournal());
        string? folder;
        IReadOnlyList<string> moved;
        try
        {
            (folder, moved, var written) = Quarantine(reason, why, utc, journal);
            journal = written ?? journal;
        }
        catch
        {
            // What was moved went back (or Quarantine says where it is); the checked copy goes too.
            TryDeleteWithSidecars(temp);
            throw;
        }

        var (shownFolder, shownFiles) = moved.Count == 0 && orphans is { } found ? (found.Folder, found.Files) : (folder, moved);
        var recovery = new SqliteRecoveryResult(utc, reason, shownFolder, shownFiles, chosen?.Name, chosen?.Utc, skipped, damaged, passedOver, chosen is null ? [] : DatedLater(chosen.Name));

        // What failed, for the answer and the banner (path-free).
        var failure = chosen is null ? "The new empty database couldn't be created" : "The snapshot " + chosen.Name + " couldn't be put in place of the database";
        var placed = false;

        // From the rename until the journal is gone: a read-only connection to what is in the database's place, so none
        // of our read-write connections is ever the last to close and checkpoint the -wal into the file (a pool
        // cleared, an idle connection the pool closes), and the file keeps the identity the journal holds, whatever the
        // pooling does. A read-only connection never checkpoints.
        IDisposable? placedGuard = null;
        OpenState state;
        try
        {
            try
            {
                // The kept snapshots before the copy goes in: a copy in place that a restart would open as
                // it is never stands there without them.
                KeepSnapshotsAtIncident(utc, chosen is null ? SqliteDatabaseStatus.RecoveredEmpty : SqliteDatabaseStatus.RestoredFromSnapshot, reason);
                if (chosen is not null)
                {
                    RememberRestore(chosen);
                }

                RecoveryStepFault?.Invoke("marker");

                // What takes the database's place, by size and SHA-256, before it does: the next open deletes that and
                // nothing else.
                journal = journal with { Step = SqliteRecoveryJournal.Installing, Placed = SqliteRecoveryJournal.Identify(temp) };
                WriteJournal(journal);
                InstallRestoreCopy(temp);

                // From here on whatever is at the database's path is ours: the copy, or the new database.
                placed = true;
                placedGuard = HoldPlacedGuard();
                RecoveryStepFault?.Invoke("installed");
                if (chosen is not null)
                {
                    failure = "The snapshot " + chosen.Name + " couldn't be opened in place of the database";
                }

                RecoveryStepFault?.Invoke("open");
                state = OpenChecked(recovery);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException)
            {
                throw Failed(failure, PluginErrorKind.Unavailable, folder, moved, placed, temp, undo, journal, placedGuard, ex);
            }

            if (state.Status is not (SqliteDatabaseStatus.RestoredFromSnapshot or SqliteDatabaseStatus.RecoveredEmpty))
            {
                // The open found the copy damaged in place, or the upgrade (or the new database's schema) failed: nothing of
                // it is kept, and the database goes back.
                var (what, kind) = (chosen, state.Status) switch
                {
                    (null, _) => ("The new empty database couldn't be created", PluginErrorKind.Unavailable),
                    (_, SqliteDatabaseStatus.ReadOnlyMigrationFailed) => (string.Create(CultureInfo.InvariantCulture, $"The snapshot {chosen.Name} couldn't be upgraded to schema {CurrentVersion}"), PluginErrorKind.Conflict),
                    (_, SqliteDatabaseStatus.ReadOnlyCorrupt) => ("The snapshot " + chosen.Name + " failed its integrity check once in place of the database", PluginErrorKind.Unavailable),
                    _ => (failure, PluginErrorKind.Unavailable)
                };
                throw Failed(what + " (" + state.Status + ")", kind, folder, moved, placed, temp, undo, journal, placedGuard, null, what);
            }

            RecoveryStepFault?.Invoke("opened");
            try
            {
                // Done: the journal goes, an earlier recovery's inside it too (what that one moved stays in its folder: an
                // admin chose to go on without it). While it is there a restart takes this recovery for one that didn't
                // finish.
                File.Delete(RecoveryJournalPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Failed("The recovery couldn't be recorded as finished (its journal couldn't be deleted)", PluginErrorKind.Unavailable, folder, moved, placed, temp, undo, journal, placedGuard, ex);
            }

            // Another database took the damaged one's place (a restore at open, an admin's, a start empty): the damage
            // marker was the damaged one's.
            ClearDamageMarker();
        }
        finally
        {
            // The journal is gone, or the put back (Failed) has closed it already.
            placedGuard?.Dispose();
        }

        if (chosen is null)
        {
            _logger.LogWarning(
                "{File} starts empty, as an admin chose ({Reason}); moved aside: {Files}. The snapshots taken before now are kept until one of them is restored",
                FilePath,
                reason,
                moved.Count == 0 ? "nothing" : folder + ": " + string.Join(", ", moved));
        }
        else if (damaged)
        {
            _logger.LogError(
                "{File} was damaged ({Reason}). It was moved to {Folder} ({Files}), and the snapshot {Snapshot} taken {SnapshotUtc} was put in its place; changes made after it are missing",
                FilePath,
                reason,
                folder,
                string.Join(", ", moved),
                chosen.Name,
                chosen.Utc);
        }
        else
        {
            _logger.LogError(
                "{File} had no data ({Reason}) while snapshots of it exist. The snapshot {Snapshot} taken {SnapshotUtc} was put in its place (moved aside first: {Files}); changes made after it are missing",
                FilePath,
                reason,
                chosen.Name,
                chosen.Utc,
                shownFiles.Count == 0 ? "nothing" : shownFolder + ": " + string.Join(", ", shownFiles));
        }

        return (recovery, state);
    }

    // A recovery's later step failed once the database was moved aside: everything is put back (PutBack), one Error says
    // what failed and what went back (or where what couldn't go back is), and the exception carries it to the answer.
    private RecoveryFailedException Failed(string logged, PluginErrorKind kind, string? folder, IReadOnlyList<string> moved, bool placed, string temp, RecoveryUndo undo, SqliteRecoveryJournalEntry journal, IDisposable? placedGuard, Exception? ex, string? failure = null)
    {
        var stuck = PutBack(folder, moved, placed, temp, undo, journal, placedGuard, failure ?? logged);
        if (stuck.Count == 0)
        {
            _logger.LogError(
                ex,
                "Did not recover {File}: {Failure}. What had been moved aside ({Moved}) was put back as it was, and nothing was changed",
                FilePath,
                logged,
                moved.Count == 0 ? "nothing" : folder + ": " + string.Join(", ", moved));
        }
        else
        {
            _logger.LogError(
                ex,
                "Did not recover {File}: {Failure}, and {Stuck} couldn't be moved back: they are in {Folder}. Move them back by hand with the server stopped, or restore a snapshot or start empty; the next start tries to put them back first",
                FilePath,
                logged,
                string.Join(", ", stuck),
                Path.Combine(Folder, folder!));
        }

        return new RecoveryFailedException(failure ?? logged, kind, folder, moved.Count, stuck, ex);
    }

    // Before a recovery moves anything: the two markers' bytes (null when there is none) and the pre-operation snapshots,
    // so that a recovery that fails later leaves them as they were (PutBack).
    private RecoveryUndo CaptureForPutBack()
    {
        return new RecoveryUndo(
            ReadMarker(KeepSnapshotsMarkerPath),
            ReadMarker(LastRestoreMarkerPath),
            _kept,
            SnapshotRotation.ListPreOp(SnapshotDirectory, StoreName, Extension).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));

        (bool Known, byte[]? Bytes) ReadMarker(string path)
        {
            try
            {
                return (true, File.Exists(path) ? File.ReadAllBytes(path) : null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not read {Marker} before a recovery; a recovery that fails leaves it as that one writes it", path);
                return (false, null);
            }
        }
    }

    // After a recovery moved the database aside and a later step failed (as the JSON store puts back): our connections
    // to what took its place are closed, with a read-only one holding the file meanwhile (ClearPoolsKeepingFiles, then
    // the recovery's own guard), so the last of them to close never checkpoints the -wal into it (a plain ClearPools
    // would: the file would then no longer have the identity in the journal, and if it couldn't be deleted a restart
    // would open it as an admin's own database, with the data left in the quarantine folder), and it is deleted with
    // its sidecars, the sidecars first (a copy of a snapshot that is still in the snapshots folder, or a new empty database: neither
    // holds anything else); the moved files go back from the quarantine folder, the sidecars first and the database
    // last, three tries each (MoveBack), and the folder (its note) goes; the two markers are as they were, and the
    // pre-operation snapshot the open took before upgrading the copy goes (the snapshot restored holds the same data).
    // The journal then goes (or the earlier recovery's is the journal again); while anything is still in the folder, or
    // what took the database's place couldn't be deleted, it stays as stuck, so the next open puts it back. Returns the
    // names that couldn't be moved back: empty when everything is as it was.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private List<string> PutBack(string? folder, IReadOnlyList<string> moved, bool placed, string temp, RecoveryUndo undo, SqliteRecoveryJournalEntry journal, IDisposable? placedGuard, string failure)
    {
        ClearPoolsKeepingFiles();
        placedGuard?.Dispose();
        TryDeleteWithSidecars(temp);
        var stuck = new List<string>();
        var complete = true;
        if (placed)
        {
            try
            {
                SqliteFiles.DeleteWithSidecars(FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Could not delete what a failed recovery put in place of {File}, so what it moved aside stays in its quarantine folder", FilePath);
                stuck.AddRange(moved);
                complete = false;
            }
        }

        if (folder is not null && complete)
        {
            var folderPath = Path.Combine(Folder, folder);
            if (MoveBack(folderPath, moved) is { } why)
            {
                _logger.LogError("Could not put back what a failed recovery of {File} moved into {Folder}: {Why}; it stays together there", FilePath, folderPath, why);
                stuck.AddRange(moved);
                complete = false;
            }
            else
            {
                RemoveQuarantineFolder(folderPath);
            }
        }

        RestoreMarker(KeepSnapshotsMarkerPath, undo.KeepMarker);
        RestoreMarker(LastRestoreMarkerPath, undo.LastRestore);
        _kept = undo.Kept;
        foreach (var taken in SnapshotRotation.ListPreOp(SnapshotDirectory, StoreName, Extension)
            .Where(s => s.Operation == SnapshotOperations.Migrate && !undo.PreOp.Contains(s.Name)))
        {
            TryDeleteWithSidecars(taken.Path);
        }

        try
        {
            if (complete)
            {
                RestoreEarlierJournal(journal.Earlier);
            }
            else
            {
                WriteJournal(journal with { Step = SqliteRecoveryJournal.Stuck, Failure = failure });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not update {Journal} after a failed recovery; the next start reads it as it is", RecoveryJournalPath);
        }

        return stuck;
    }

    private void RestoreMarker(string path, (bool Known, byte[]? Bytes) before)
    {
        if (!before.Known)
        {
            return;
        }

        try
        {
            if (before.Bytes is null)
            {
                File.Delete(path);
            }
            else
            {
                File.WriteAllBytes(path, before.Bytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not put {Marker} back as it was after a failed recovery", path);
        }
    }

    // A quarantine folder whose files all went back: its note goes, then the folder, if nothing else is in it.
    private void RemoveQuarantineFolder(string folderPath)
    {
        try
        {
            File.Delete(Path.Combine(folderPath, QuarantineNoteName));
            Directory.Delete(folderPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not remove the quarantine folder {Folder}, whose files were all moved back", folderPath);
        }
    }

    // Moves what a recovery moved into its quarantine folder back next to the database, the sidecars first and the
    // database last, three tries each: the database is never at its path without the -wal it was found with, whenever
    // the process stops. Nothing moves while something else is in the way (a folder or a file in the place of one of
    // them); should a move fail, the ones already back return to the folder, so everything stays together there.
    // Returns null when all of them are back, else why not.
    private string? MoveBack(string folderPath, IReadOnlyList<string> names)
    {
        var order = names.Where(n => !IsDatabaseName(n)).Concat(names.Where(IsDatabaseName)).ToList();
        foreach (var name in order)
        {
            var target = Path.Combine(Folder, name);
            if (Directory.Exists(target))
            {
                return "a folder is in the place of " + name;
            }

            if (File.Exists(target))
            {
                return "another " + name + " is in its place";
            }
        }

        var back = new List<string>();
        foreach (var name in order)
        {
            try
            {
                MoveWithRetries(Path.Combine(folderPath, name), Path.Combine(Folder, name), "moveback:" + name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                foreach (var returned in back)
                {
                    try
                    {
                        File.Move(Path.Combine(Folder, returned), Path.Combine(folderPath, returned));
                    }
                    catch (Exception again) when (again is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogError(again, "Could not move {Name} into {Folder} again, beside the rest of what a recovery moved there", returned, folderPath);
                    }
                }

                return name + " couldn't be moved back (" + ex.Message + ")";
            }

            back.Add(name);
            RecoveryStepFault?.Invoke("putback:" + name);
        }

        return null;
    }

    // A file moved by a recovery, three tries (InstallRestoreCopy's): a scanner or an indexer holding it a moment is no
    // reason to leave the database's files apart. step is the test hook's name for each try.
    private void MoveWithRetries(string from, string to, string step)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                RecoveryStepFault?.Invoke(step);
                File.Move(from, to);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 3)
            {
                _logger.LogDebug(ex, "Could not move {From} to {To} (try {Attempt}); trying again", from, to, attempt);
                Thread.Sleep(100 * attempt);
            }
        }
    }

    private bool IsDatabaseName(string name) => string.Equals(name, Path.GetFileName(FilePath), StringComparison.OrdinalIgnoreCase);

    // Newest first, but after a restore the snapshots taken since come first, then the restored snapshot, then the
    // rest: the "restore" pre-operation snapshot taken just before a restore holds the state that was replaced
    // (LastRestoreMarkerPath). Snapshots dated more than a day after now go last, in that order: their names say
    // nothing about their age.
    private List<StoreSnapshot> RecoveryCandidates()
    {
        var all = SnapshotRotation.ListNewestFirst(SnapshotDirectory, StoreName, Extension);
        var ordered = ReadLastRestore() is { } last ? SnapshotRotation.AfterLastRestore(all, last) : all;

        var now = UtcNow();
        return ordered.Where(s => !SnapshotRotation.IsFutureDated(s, now)).Concat(ordered.Where(s => SnapshotRotation.IsFutureDated(s, now))).ToList();
    }

    private void RememberRestore(StoreSnapshot snapshot)
    {
        try
        {
            File.WriteAllText(LastRestoreMarkerPath, snapshot.Name + "\n" + UtcNow().ToString("O", CultureInfo.InvariantCulture) + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not write {Marker}", LastRestoreMarkerPath);
        }
    }

    private (string Name, DateTime Utc)? ReadLastRestore()
    {
        try
        {
            if (!File.Exists(LastRestoreMarkerPath))
            {
                return null;
            }

            var lines = File.ReadAllLines(LastRestoreMarkerPath);
            if (lines.Length >= 2
                && !string.IsNullOrWhiteSpace(lines[0])
                && DateTime.TryParse(lines[1].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
            {
                return (lines[0].Trim(), utc);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read {Marker}", LastRestoreMarkerPath);
        }

        return null;
    }

    // At open the check's own connection creates an empty -wal and a -shm beside a database a clean stop left alone; they
    // hold nothing of it, so they don't go into the quarantine as if they had been found. A -wal that was there (a crash),
    // or one with frames, always goes.
    private void DeleteSidecarsOfTheCheck(IReadOnlySet<string> foundBeforeCheck)
    {
        var wal = FilePath + "-wal";
        if (foundBeforeCheck.Contains(Path.GetFileName(wal)) || (File.Exists(wal) && new FileInfo(wal).Length > 0))
        {
            return;
        }

        foreach (var created in SqliteFiles.ListSidecars(FilePath).Where(p => !foundBeforeCheck.Contains(Path.GetFileName(p))))
        {
            try
            {
                File.Delete(created);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not delete {Path}, which the integrity check created; it goes into the quarantine folder", created);
            }
        }
    }

    // Renames the checked copy (or start empty's new database) into place, three tries; the last failure throws, and the
    // recovery then puts the database back (PutBack), so it is never left missing (a new, empty one would be created at the
    // next use) while its data waits in the quarantine folder.
    private void InstallRestoreCopy(string temp) => MoveWithRetries(temp, FilePath, "install");

    // Start empty's new database, made beside the database as a snapshot's copy is (RestoreTempSuffix): an empty file in WAL
    // mode with nothing beside it, so what takes the database's place has an identity the journal holds before the rename,
    // and the open after it writes only to the -wal while it gives it its schema.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PrepareEmptyDatabase(string temp)
    {
        SqliteFiles.DeleteWithSidecars(temp);
        using (var connection = OpenConnection(FileConnectionString(temp, readOnly: false), null))
        {
            Scalar(connection, null, "PRAGMA journal_mode=WAL;");
        }

        foreach (var sidecar in SqliteFiles.ListSidecars(temp))
        {
            File.Delete(sidecar);
        }
    }

    // Copies a snapshot next to the database and checks the copy: from this or an older version, integrity_check ok, in
    // rollback mode (a WAL-mode copy is switched first, so nothing is left beside it). Unusable: it isn't such a database
    // or it is damaged (SQLITE_CORRUPT, SQLITE_NOTADB, a failed check), so the next one is tried. Unreadable: it couldn't
    // be copied, opened or checked for any other reason (in use, a read error, a full disk), which says nothing about it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private RestoreCopy PrepareRestoreCopy(StoreSnapshot snapshot, string temp, out string? detail)
    {
        detail = null;

        // A snapshot this server may not read (an ACL) stays so whatever the retries, unlike one in use: it is passed
        // over, named in the banner with one Warning, as the JSON store does, rather than keeping the database Unavailable
        // with a retry every 5 s that could never succeed.
        if (MayNotRead(snapshot.Path))
        {
            detail = NoPermission;
            _logger.LogWarning("Passed over the snapshot {Snapshot} for the restore of {File}: {Reason}", snapshot.Name, FilePath, NoPermission);
            return RestoreCopy.Unusable;
        }

        try
        {
            SqliteFiles.DeleteWithSidecars(temp);
            File.Copy(snapshot.Path, temp);
            if (!SqliteFiles.TryReadHeader(temp, out var header))
            {
                detail = "its copy couldn't be read";
                LogSnapshotInUse(snapshot.Name, detail);
                SqliteFiles.DeleteWithSidecars(temp);
                return RestoreCopy.Unreadable;
            }

            if (header is null || header.Value.UserVersion > CurrentVersion)
            {
                _logger.LogWarning("Skipped the snapshot {Snapshot} for the restore of {File}: it isn't a database of this or an older version", snapshot.Name, FilePath);
                SqliteFiles.DeleteWithSidecars(temp);
                return RestoreCopy.Unusable;
            }

            if (header.Value.IsWal)
            {
                using var connection = OpenConnection(FileConnectionString(temp, readOnly: false), null);
                Scalar(connection, null, "PRAGMA journal_mode=DELETE;");
            }

            var check = CheckFile(temp);
            if (check.IsInconclusive)
            {
                detail = check.IoError;
                LogSnapshotInUse(snapshot.Name, check.IoError);
                SqliteFiles.DeleteWithSidecars(temp);
                return RestoreCopy.Unreadable;
            }

            if (!check.Ok)
            {
                _logger.LogWarning("Skipped the snapshot {Snapshot} for the restore of {File}: it failed its integrity check ({Check})", snapshot.Name, FilePath, check.FirstMessage);
                SqliteFiles.DeleteWithSidecars(temp);
                return RestoreCopy.Unusable;
            }

            // Checked, then switched to WAL as the live database is (its last connection closing leaves nothing beside it):
            // the open after the rename then changes nothing in the file, so it stays the one whose identity the recovery's
            // journal holds until the recovery is done.
            using (var wal = OpenConnection(FileConnectionString(temp, readOnly: false), null))
            {
                Scalar(wal, null, "PRAGMA journal_mode=WAL;");
            }

            foreach (var sidecar in SqliteFiles.ListSidecars(temp))
            {
                File.Delete(sidecar);
            }

            return RestoreCopy.Ready;
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            _logger.LogWarning(ex, "Skipped the snapshot {Snapshot} for the restore of {File}: it is damaged", snapshot.Name, FilePath);
            TryDeleteWithSidecars(temp);
            return RestoreCopy.Unusable;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Deleted since it was listed: there is nothing to try again.
            _logger.LogWarning(ex, "Skipped the snapshot {Snapshot} for the restore of {File}: it is gone", snapshot.Name, FilePath);
            TryDeleteWithSidecars(temp);
            return RestoreCopy.Unusable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            // In use (a sharing or lock violation), a full disk, or no access to write the copy: tried again later.
            detail = ex.Message;
            LogSnapshotInUse(snapshot.Name, ex.Message);
            TryDeleteWithSidecars(temp);
            return RestoreCopy.Unreadable;
        }
    }

    // A snapshot that couldn't be read just then: a Warning the first time, Debug while the same one is tried again (every
    // OpenRetryInterval at open), until a restore or an open succeeds.
    private void LogSnapshotInUse(string name, string? error)
    {
        if (string.Equals(Interlocked.Exchange(ref _snapshotInUseLogged, name), name, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("The snapshot {Snapshot} still couldn't be read for the restore of {File} ({Error})", name, FilePath, error);
            return;
        }

        _logger.LogWarning(
            "The snapshot {Snapshot} couldn't be read for the restore of {File} just now ({Error}); it is tried again, and the next attempts are logged at Debug",
            name,
            FilePath,
            error);
    }

    // Moves the database, -wal, -shm and -journal that exist together into a new quarantine folder, the database first;
    // with none of them there, no folder is made (null). The journal, when one is given (a recovery's), comes first:
    // with the folder's name and the files about to move, flushed to the disk, before the folder is made (a server
    // stopped between the folder and the journal would leave a folder no open would ever remove, whose note says files
    // have been moved into it), so a server stopped at any point leaves what the next open needs to put them back
    // together and to remove a folder nothing was moved into. Then the folder and its note, before the first move, so
    // the folder holds a file only with its note; the note says what is moved there, and that a file it names that
    // isn't there was never moved (true whenever the server stops). The journal is written even with nothing to move,
    // since a recovery then still puts a file in the database's place. If the folder can't be made, or one file can't
    // be moved, the ones already moved go back (MoveBack), the folder goes, the journal is as it was, and IOException
    // says why: a database must never be left beside another one's WAL. If they can't go back either,
    // RecoveryFailedException says where they are, and the journal stays, as stuck.
    private (string? Folder, IReadOnlyList<string> Moved, SqliteRecoveryJournalEntry? Journal) Quarantine(string reason, string why, DateTime utc, SqliteRecoveryJournalEntry? journal)
    {
        var files = SqliteFiles.SidecarSuffixes.Select(s => FilePath + s).Prepend(FilePath).Where(File.Exists).ToList();
        string? folder = null;
        if (files.Count > 0)
        {
            var stem = Path.Combine(Folder, QuarantinePrefix + utc.ToString(TimestampFormat, CultureInfo.InvariantCulture));
            folder = stem;
            for (var n = 1; Directory.Exists(folder) || File.Exists(folder); n++)
            {
                folder = string.Create(CultureInfo.InvariantCulture, $"{stem}-{n}");
            }
        }

        var names = files.Select(f => Path.GetFileName(f)).ToList();
        if (journal is not null)
        {
            journal = journal with { Folder = folder is null ? null : Path.GetFileName(folder), Files = names };
            try
            {
                WriteJournal(journal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException("Could not write the journal " + RecoveryJournalPath + " before anything of " + FilePath + " was moved: " + ex.Message, ex);
            }

            RecoveryStepFault?.Invoke("journal");
        }

        if (folder is null)
        {
            return (null, [], journal);
        }

        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (journal is not null)
            {
                TryRestoreEarlierJournal(journal.Earlier);
            }

            throw new IOException("Could not make the quarantine folder " + folder + " for " + FilePath + ": " + ex.Message, ex);
        }

        try
        {
            File.WriteAllText(
                Path.Combine(folder, QuarantineNoteName),
                string.Create(CultureInfo.InvariantCulture, $"On {utc:O}, {string.Join(", ", names)} of {FilePath} were to be moved into this folder because {why}. Each of them that is in this folder was moved here; one that isn't was never moved (the server stopped first) and is still next to the database.{Environment.NewLine}{reason}{Environment.NewLine}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not write the note in {Folder}", folder);
        }

        RecoveryStepFault?.Invoke("folder");

        var moved = new List<string>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            try
            {
                File.Move(file, Path.Combine(folder, name));
                moved.Add(name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (MoveBack(folder, moved) is { } stuck)
                {
                    _logger.LogError(ex, "Could not move {Path} into {Folder}, nor put back what was moved before it: {Why}", file, folder, stuck);
                    if (journal is not null)
                    {
                        TryWriteJournal(journal with { Step = SqliteRecoveryJournal.Stuck, Failure = "The database couldn't be moved aside" });
                    }

                    throw new RecoveryFailedException("The database couldn't be moved aside", PluginErrorKind.Unavailable, Path.GetFileName(folder), moved.Count, moved, ex);
                }

                RemoveQuarantineFolder(folder);
                if (journal is not null)
                {
                    TryRestoreEarlierJournal(journal.Earlier);
                }

                throw new IOException("Could not move " + file + " into " + folder + ": " + ex.Message, ex);
            }

            RecoveryStepFault?.Invoke("moved:" + name);
        }

        return (Path.GetFileName(folder), moved, journal);
    }

    private void TryRestoreEarlierJournal(SqliteRecoveryJournalEntry? earlier)
    {
        try
        {
            RestoreEarlierJournal(earlier);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not update {Journal}; the next open finds what it names back in place", RecoveryJournalPath);
        }
    }

    private void TryWriteJournal(SqliteRecoveryJournalEntry entry)
    {
        try
        {
            WriteJournal(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not update {Journal}; the next start reads it as it was", RecoveryJournalPath);
        }
    }

    // -wal or -shm without their database (the file deleted by hand, or moved away), at every open that finds the database
    // missing, before anything else: never let a database start, or be copied back, beside them, where
    // SQLite would replay another database's log. Returns where they went, or null when there were none.
    private (string Folder, IReadOnlyList<string> Files)? QuarantineOrphanSidecars()
    {
        var sidecars = SqliteFiles.ListSidecars(FilePath);
        if (sidecars.Count == 0)
        {
            return null;
        }

        var (folder, moved, _) = Quarantine("the database file was missing, but its " + string.Join(", ", sidecars.Select(p => Path.GetFileName(p))) + " were there", "they were found without their database", UtcNow(), journal: null);
        _logger.LogWarning("{File} was missing but its sidecars were there; they were moved to {Folder} ({Files}) before anything else", FilePath, folder, string.Join(", ", moved));
        return folder is null ? null : (folder, moved);
    }
}
