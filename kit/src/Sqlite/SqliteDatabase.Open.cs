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
    [MethodImpl(MethodImplOptions.NoInlining)]
    private OpenState OpenCore()
    {
        Directory.CreateDirectory(Folder);
        _walFramesAtOpen = HasWalFrames();
        _keptAside = null;
        LoadKeepSnapshotsMarker();
        DeleteLeftoversOfAStop();

        // A recovery the process before didn't finish: what it moved goes back before anything looks at the files.
        if (ResumeInterruptedRecovery() is { } stuck)
        {
            return stuck;
        }

        // A newer version's database is never written, not even its journal mode: its header is read first...
        if (SqliteFiles.ReadHeader(FilePath) is { } header && header.UserVersion > CurrentVersion)
        {
            return OpenNewer(header.UserVersion);
        }

        if (!File.Exists(FilePath))
        {
            // A -wal or -shm without its database goes first, whatever happens next: a good database
            // copied back later, while no snapshot could be restored, would replay another database's log.
            var orphans = QuarantineOrphanSidecars();

            // Deleted by hand, a manual restore half done, or a backup of snapshots/ alone put back: with snapshots of
            // its data there, the newest good one is restored, and a new database never starts empty beside them on its
            // own (the daily rotation would then delete the last copies of the data).
            if (DataSnapshotsExist())
            {
                return RecoverAtOpen("the database file was missing", null, damaged: false, version: null, orphans);
            }

            return OpenChecked(null);
        }

        // The sidecars as found, before the first connection of ours (the probe's included) makes an empty -wal and a -shm.
        var found = SqliteFiles.ListSidecars(FilePath).Select(p => Path.GetFileName(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // ...then through the -wal, on a read-only connection, before any read-write one: a newer version's upgrade still
        // only in the -wal (a crash before the checkpoint) is never checkpointed into the file, nor checked read-write.
        var version = ProbeUserVersion();
        if (version > CurrentVersion)
        {
            return OpenNewer(version.Value);
        }

        string? confirmed;
        try
        {
            // Damage found at run time (DamageMarkerPath) is checked with integrity_check, which sees what quick_check
            // doesn't (a damaged index, for one); otherwise quick_check, and integrity_check before anything is moved.
            confirmed = ReadDamageMarker() is { } marked
                ? RecheckMarkedDamage(marked)
                : CheckLive() is { } problem ? ConfirmDamage(problem) : null;
        }
        catch (RetryLaterException)
        {
            // Tried again in a moment: the check's read-write connection mustn't wait in the pool meanwhile, where closing
            // it last would checkpoint the WAL into a file that may be damaged; and the empty -wal and the -shm our own
            // connections made go, so the next attempt finds the files as they were.
            ClearPoolsKeepingFiles();
            DeleteSidecarsOfTheCheck(found);
            throw;
        }

        if (confirmed is not null)
        {
            return RecoverAtOpen(confirmed, found, damaged: true, version);
        }

        if (version == 0 && !HasTables() && DataSnapshotsExist())
        {
            return RecoverAtOpen("the database file was empty: schema 0, no tables", found, damaged: false, version);
        }

        return OpenChecked(null);
    }

    // The restore at open of a damaged database, or of a missing or empty one whose data has snapshots: the newest
    // snapshot that passes takes its place (RestoredFromSnapshot). With none passing, nothing is moved and the database
    // is ReadOnlyCorrupt, its undamaged tables readable; only an admin starts it empty. A snapshot that can't be read
    // just then makes the open fail (Unavailable, RetryLaterException), nothing moved, and the next use tries again. A
    // snapshot that can't be put in place once the database was moved aside (renamed, opened, checked again, upgraded):
    // what was moved is put back as it was found, and the database is ReadOnlyCorrupt with a banner that says so, until
    // an admin restores a snapshot or starts empty, or a restart tries again (as for the JSON store). orphans: the
    // sidecars found without their database, already moved into their own quarantine folder, named by the recovery's
    // banner when it moved nothing else.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private OpenState RecoverAtOpen(string problem, IReadOnlySet<string>? found, bool damaged, int? version, (string Folder, IReadOnlyList<string> Files)? orphans = null)
    {
        (SqliteRecoveryResult Recovery, OpenState State)? done;
        IReadOnlyList<string> tried;
        try
        {
            done = Recover(problem, null, found, startEmpty: false, damaged, out tried, orphans);
        }
        catch (RetryLaterException)
        {
            throw;
        }
        catch (RecoveryFailedException ex)
        {
            var what = (damaged ? "The data failed its integrity check (" : "The data wasn't there (") + problem + "). ";
            if (ex.Stuck.Count > 0)
            {
                // The journal stays (stuck): the next open puts it back first, once nothing is in the way.
                return new OpenState(SqliteDatabaseStatus.ReadOnlyCorrupt, version, version, null, what + SqliteMessages.RecoveryNotPutBack(ex.Failure, ex.Folder!), true, StuckProblem(problem, ex.Folder!), Missing: true);
            }

            if (damaged)
            {
                HoldCorruptGuard();
            }

            return new OpenState(
                SqliteDatabaseStatus.ReadOnlyCorrupt,
                version,
                version,
                null,
                what + ex.Failure + (ex.Moved == 0 ? string.Empty : ", so what had been moved aside was put back as it was found")
                    + ", and nothing can be changed. Restore a snapshot or start empty from the plugin's settings page, or restart the server to try again. The server log has the details.",
                true,
                problem,
                Missing: !damaged);
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "{File} is damaged or missing ({Reason}) but what was there couldn't be moved aside; it is read-only, and nothing was changed", FilePath, problem);
            if (damaged)
            {
                HoldCorruptGuard();
            }

            return new OpenState(
                SqliteDatabaseStatus.ReadOnlyCorrupt,
                version,
                version,
                null,
                (damaged ? "The data failed its integrity check (" : "The data wasn't there (") + problem + ") and couldn't be moved aside, so nothing can be changed. Close any program that has the database open, then restart the server.",
                true,
                problem,
                Missing: !damaged);
        }

        if (done is { } restored)
        {
            Interlocked.Increment(ref _restores);
            return restored.State;
        }

        var triedText = tried.Count == 0 ? "there is no snapshot yet" : "tried: " + string.Join(", ", tried);
        var later = DatedLater(null);
        var laterText = later.Count == 0 ? string.Empty : " Dated later than now (the clock is wrong now, or was when they were taken), so tried last: " + string.Join(", ", later) + ".";
        string message;
        if (damaged)
        {
            _logger.LogError(
                "{File} is damaged ({Reason}) and no snapshot passed its integrity check ({Tried}). Nothing was moved: it is read-only, its undamaged tables can still be read, and only an admin can start it empty",
                FilePath,
                problem,
                triedText);
            message = "The data failed its integrity check (" + problem + ") and no snapshot passed its own (" + triedText + "), so nothing was moved and nothing can be changed; undamaged data can still be read. To go on, start empty from the plugin's settings page (the damaged database is moved to a quarantine folder and the snapshots are kept), then import an export." + laterText;
            HoldCorruptGuard();
        }
        else
        {
            _logger.LogError(
                "{File} has no data ({Reason}) while snapshots of it exist, and none of them could be restored ({Tried}). Nothing was created: it is read-only until an admin restores a snapshot or starts it empty",
                FilePath,
                problem,
                triedText);
            message = "The data wasn't there (" + problem + ") and none of its snapshots could be restored (" + triedText + "), so nothing can be changed. Restore a snapshot, or start empty, from the plugin's settings page; the snapshots are kept." + laterText;
        }

        return new OpenState(SqliteDatabaseStatus.ReadOnlyCorrupt, version, version, null, message, true, problem, Missing: !damaged);
    }

    // After a recovery (or with no database yet): open, check again, upgrade.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private OpenState OpenChecked(SqliteRecoveryResult? recovery)
    {
        if (recovery is not null && File.Exists(FilePath) && CheckLive() is { } again)
        {
            // The checked snapshot failed in place: never loop; the database stays read-only.
            HoldCorruptGuard();
            return new OpenState(SqliteDatabaseStatus.ReadOnlyCorrupt, null, null, null, "The data failed its integrity check again after it was restored (" + again + "); nothing can be changed. The server log has the details.", true, again);
        }

        int version;
        using (var connection = OpenConnection(PooledConnectionString(), WritablePragmas))
        {
            version = ReadUserVersion(connection, null);
            WarnUnlessWal(connection);
        }

        if (version > CurrentVersion)
        {
            // Newer frames in a -wal (a newer version's upgrade, then a crash): the read-only probe at open catches that
            // first; this stays for a file that changed in between.
            ClearPools();
            return OpenNewer(version);
        }

        int? migratedFrom = null;
        var created = version == 0 && !HasTables();
        if (version < CurrentVersion)
        {
            if (!created && TakePreOpSnapshot(SnapshotOperations.Migrate, null) is null)
            {
                const string NoSnapshot = "The data couldn't be upgraded because the snapshot before the upgrade couldn't be taken; nothing was changed. The server log has the details.";
                _logger.LogError("Did not upgrade {File} from schema {From} to {To}: the pre-operation snapshot failed", FilePath, version, CurrentVersion);
                return new OpenState(SqliteDatabaseStatus.ReadOnlyMigrationFailed, version, version, null, NoSnapshot, false);
            }

            // In a recovery the upgrade's frames stay in the -wal until the journal is gone, so the file in place is still
            // the one whose identity the journal holds, should the server stop meanwhile.
            var failure = Migrate(version, holdCheckpoints: recovery is not null);
            if (failure is not null)
            {
                return new OpenState(SqliteDatabaseStatus.ReadOnlyMigrationFailed, version, version, null, failure, false);
            }

            if (!created)
            {
                migratedFrom = version;
                _logger.LogInformation("Upgraded {File} from schema {From} to {To}", FilePath, version, CurrentVersion);
            }
        }

        // A VacuumAfter step's VACUUM that failed at an earlier open (its marker is there): tried again now, before any other
        // use, never in a recovery's open (whose frames stay in the -wal) nor right after the upgrade that just tried it.
        if (recovery is null && version == CurrentVersion && !created && File.Exists(VacuumPendingPath))
        {
            RetryPendingVacuum();
        }

        _lastRecovery = recovery ?? _lastRecovery;
        if (recovery is not null)
        {
            return new OpenState(
                recovery.RestoredFrom is null ? SqliteDatabaseStatus.RecoveredEmpty : SqliteDatabaseStatus.RestoredFromSnapshot,
                version,
                CurrentVersion,
                migratedFrom,
                RecoveryMessage(recovery),
                false);
        }

        return new OpenState(
            migratedFrom is null ? SqliteDatabaseStatus.Ok : SqliteDatabaseStatus.Migrated,
            created ? null : version,
            CurrentVersion,
            migratedFrom,
            migratedFrom is null ? null : string.Create(CultureInfo.InvariantCulture, $"The data was upgraded from schema {migratedFrom} to {CurrentVersion}; a snapshot from before the upgrade was kept."),
            false);
    }

    private static string RecoveryMessage(SqliteRecoveryResult recovery)
    {
        if (recovery.RestoredFrom is null)
        {
            return (recovery.QuarantineFolder is null ? "An admin chose to start empty" : "An admin chose to start empty, and the data was moved to " + recovery.QuarantineFolder)
                + "; the earlier snapshots are kept. Import an export, or restore one of them, to bring the data back.";
        }

        var restored = string.Create(
            CultureInfo.InvariantCulture,
            $"it was restored from the snapshot {recovery.RestoredFrom} taken {recovery.SnapshotUtc:yyyy-MM-dd HH:mm} UTC, so changes made in the {recovery.LostSpan} before the restore are missing.");
        if (recovery.PassedOver is { Count: > 0 } passed)
        {
            restored += " Passed over first: " + string.Join(", ", passed) + ".";
        }

        if (recovery.DatedLater is { Count: > 0 } later)
        {
            restored += " Dated later than now, so tried last: " + string.Join(", ", later)
                + ". If the clock is wrong now rather than when they were taken, they may hold newer data than the snapshot restored: they are kept too, so restore the one you want on the plugin's settings page.";
        }

        restored += " Every snapshot is kept until you restore one of them.";

        if (recovery.Damaged)
        {
            return "The data was damaged and was moved to " + recovery.QuarantineFolder + "; " + restored;
        }

        return "The data wasn't there (" + recovery.Reason + ")"
            + (recovery.QuarantineFolder is null ? string.Empty : ", and what was found in its place was moved to " + recovery.QuarantineFolder)
            + "; " + restored;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private OpenState OpenNewer(int version)
    {
        _logger.LogError(
            "{File} was written by a newer plugin version (schema {Version}; this version knows up to {Current}); it is read-only and nothing is changed",
            FilePath,
            version,
            CurrentVersion);
        var state = new OpenState(SqliteDatabaseStatus.ReadOnlyNewerVersion, version, version, null, SqliteMessages.NewerVersion, true);
        try
        {
            using var connection = OpenConnection(ReadOnlyConnectionString(), ReadOnlyPragmas);
            var check = RunCheck(connection, SqliteCheckResult.QuickCheck);
            _lastQuickCheck = check;
            if (!check.Ok)
            {
                _logger.LogError("{File} of a newer plugin version failed its quick_check ({Check}); it is left as it is", FilePath, check.FirstMessage);
            }
        }
        catch (SqliteException ex)
        {
            _lastQuickCheck = new SqliteCheckResult(SqliteCheckResult.QuickCheck, UtcNow(), false, [DescribeSqliteError(ex)]);
            _logger.LogError(ex, "{File} of a newer plugin version couldn't be checked; it is left as it is", FilePath);
        }

        return state;
    }

    // user_version through the -wal on a read-only, unpooled connection, which never checkpoints: null when the file is
    // damaged (SQLITE_CORRUPT, SQLITE_NOTADB; the check finds it next); any other error (locked, no access) propagates and
    // the database is Unavailable, with nothing changed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int? ProbeUserVersion()
    {
        try
        {
            using var connection = OpenConnection(FileConnectionString(FilePath, readOnly: true), ReadOnlyPragmas);
            return ReadUserVersion(connection, null);
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            return null;
        }
    }

    // quick_check on the live database: null when it passes, else why. SQLITE_CORRUPT and SQLITE_NOTADB count as a failed
    // check. A line that reports a failure to read (SqliteCheckResult.IsInconclusive), and any other error (locked, no
    // access), make the open fail: the database is Unavailable, nothing is moved, and the next use tries again.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? CheckLive()
    {
        SqliteCheckResult check;
        try
        {
            using var connection = OpenConnection(PooledConnectionString(), WritablePragmas);
            check = RunCheck(connection, SqliteCheckResult.QuickCheck);
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            var reason = DescribeSqliteError(ex);
            _lastQuickCheck = new SqliteCheckResult(SqliteCheckResult.QuickCheck, UtcNow(), false, [reason]);
            return reason;
        }

        _lastQuickCheck = check;
        if (check.Ok)
        {
            return null;
        }

        if (check.IsInconclusive)
        {
            throw new RetryLaterException("The quick_check of " + FilePath + " couldn't read part of the file (" + check.IoError + "); nothing was moved, and it is checked again at the next use");
        }

        return "quick_check: " + check.Summary;
    }

    // At open, with a damage marker: integrity_check on a fresh read-only, unpooled connection. It passes: the marker
    // goes and the open goes on (repaired by hand, or the damage was in a page cache only). Only indexes are damaged: they
    // are rebuilt (TryReindex), the marker goes and the open goes on. Otherwise: the reason, for the restore of the newest
    // good snapshot. A check that can't read part of the file: the open fails and is tried again, nothing moved.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? RecheckMarkedDamage(string marked)
    {
        _logger.LogWarning("{File} was found damaged before the restart ({Marked}); it is checked with integrity_check", FilePath, marked);
        var check = CheckFile(FilePath);
        _lastQuickCheck = check;
        if (check.Ok)
        {
            _logger.LogWarning("{File} passes integrity_check now; it is opened as it is", FilePath);
            ClearDamageMarker();
            return null;
        }

        if (check.IsInconclusive)
        {
            throw new RetryLaterException("The integrity_check of " + FilePath + " that a damage marker asked for couldn't read part of the file (" + check.IoError + "); nothing was moved, and it is checked again at the next use");
        }

        var reason = "integrity_check: " + check.Summary;
        if (!IsIndexesOnly(check))
        {
            return reason;
        }

        if (TryReindex(reason + " (found before the restart: " + marked + ")") is not { } failed)
        {
            ClearDamageMarker();
            return null;
        }

        _logger.LogError("{File}: rebuilding its indexes didn't repair it ({Failed}); the newest good snapshot is restored instead", FilePath, failed);
        return reason + "; " + failed;
    }

    // Only indexes damaged (IsIndexesOnly): a copy of the database as found, then REINDEX on a read-write connection of its
    // own (the tables are the source of the indexes), then integrity_check again. Null when it repaired the database; else
    // why not (the copy, REINDEX, or the check after it failed), and the open restores a snapshot.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? TryReindex(string reason)
    {
        var utc = UtcNow();
        string folder;
        var copied = new List<string>();
        try
        {
            var stem = Path.Combine(Folder, QuarantinePrefix + utc.ToString(TimestampFormat, CultureInfo.InvariantCulture) + "-reindex");
            folder = stem;
            for (var n = 1; Directory.Exists(folder) || File.Exists(folder); n++)
            {
                folder = string.Create(CultureInfo.InvariantCulture, $"{stem}-{n}");
            }

            Directory.CreateDirectory(folder);
            foreach (var file in SqliteFiles.SidecarSuffixes.Select(s => FilePath + s).Prepend(FilePath).Where(File.Exists))
            {
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
                copied.Add(Path.GetFileName(file));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "the database couldn't be copied aside before REINDEX (" + ex.Message + ")";
        }

        try
        {
            using (var connection = OpenConnection(UnpooledConnectionString(), WritablePragmas))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "REINDEX;";
                command.ExecuteNonQuery();
            }

            var after = CheckFile(FilePath);
            if (!after.Ok)
            {
                return "integrity_check after REINDEX: " + after.Summary;
            }
        }
        catch (SqliteException ex)
        {
            return "REINDEX failed: " + DescribeSqliteError(ex);
        }

        _lastReindex = new SqliteReindexResult(utc, reason, Path.GetFileName(folder), copied);
        _logger.LogWarning("{File}: only its indexes were damaged ({Reason}); they were rebuilt from the tables (REINDEX), and the database as found is kept in {Folder}", FilePath, reason, Path.GetFileName(folder));
        return null;
    }

    // Whether every line of a failed integrity_check names an index whose entries don't match its table: the tables read
    // intact, so REINDEX can rebuild the indexes from them. A check that lists only its first lines is judged on those;
    // the check after REINDEX catches the rest.
    internal static bool IsIndexesOnly(SqliteCheckResult check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return check.IsDamaged && check.Messages.Count > 0 && check.Messages.All(m => IsIndexLine(m.Trim()));
    }

    private static bool IsIndexLine(string line)
        => (line.StartsWith("row ", StringComparison.Ordinal) && line.Contains(" missing from index ", StringComparison.Ordinal))
            || line.StartsWith("wrong # of entries in index ", StringComparison.Ordinal)
            || line.StartsWith("non-unique entry in index ", StringComparison.Ordinal)
            || line.StartsWith("non-unique entry in UNIQUE index ", StringComparison.Ordinal);

    // The damage marker (DamageMarkerPath): what was found and when, written by MarkCorrupt, read at open. Best effort: a
    // marker that can't be written leaves the database as before (found again at open only by a check that sees it).
    private void WriteDamageMarker(string reason, bool indexesOnly)
    {
        try
        {
            var text = new JsonObject { ["Utc"] = UtcNow(), ["Reason"] = reason, ["IndexesOnly"] = indexesOnly }.ToJsonString();
            var temp = DamageMarkerPath + TempSuffix;
            File.WriteAllText(temp, text);
            File.Move(temp, DamageMarkerPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The damage marker of {File} couldn't be written; a restart finds the damage only if its check sees it", FilePath);
        }
    }

    // The marker's reason, or null without one; a marker that can't be read still says the database was found damaged.
    private string? ReadDamageMarker()
    {
        if (!File.Exists(DamageMarkerPath))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(DamageMarkerPath))?["Reason"]?.GetValue<string>() ?? "a damage marker without a reason";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return "a damage marker that couldn't be read (" + ex.Message + ")";
        }
    }

    private void ClearDamageMarker()
    {
        try
        {
            File.Delete(DamageMarkerPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The damage marker of {File} couldn't be deleted; the next open checks the database again", FilePath);
        }
    }

    // Before anything is moved at open: after a pause, integrity_check on a fresh read-only, unpooled connection (none of
    // the first check's cached pages) must find damage too. It passes: the first failure was transient, and the database
    // is opened as it is. It can't read part of the file: the open fails and is tried again. Returns the reason, or null.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? ConfirmDamage(string problem)
    {
        _logger.LogWarning("{File} failed its quick_check at open ({Problem}); it is checked again with integrity_check before anything is moved", FilePath, problem);
        RecoveryStepFault?.Invoke("confirm");
        if (DamageRecheckDelay > TimeSpan.Zero)
        {
            Thread.Sleep(DamageRecheckDelay);
        }

        var check = CheckFile(FilePath);
        _lastQuickCheck = check;
        if (check.Ok)
        {
            _logger.LogWarning("{File} passed integrity_check on a fresh connection after its quick_check failed ({Problem}); it is opened as it is", FilePath, problem);
            return null;
        }

        if (check.IsInconclusive)
        {
            throw new RetryLaterException("The integrity_check of " + FilePath + " that confirms damage couldn't read part of the file (" + check.IoError + "); nothing was moved, and it is checked again at the next use");
        }

        return problem;
    }

    // Whether a snapshot of this database's data exists: a daily or pre-operation one with user_version 1 or more, or one
    // that can't be read just now (it may well be). Then a missing or empty database is restored, never started empty.
    private bool DataSnapshotsExist()
        => SnapshotRotation.List(SnapshotDirectory, StoreName, Extension)
            .Concat(SnapshotRotation.ListPreOp(SnapshotDirectory, StoreName, Extension))
            .Any(s => !SqliteFiles.TryReadHeader(s.Path, out var header) || header is { UserVersion: >= 1 });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool HasTables()
    {
        using var connection = OpenConnection(PooledConnectionString(), WritablePragmas);
        return Convert.ToInt64(Scalar(connection, null, "SELECT COUNT(*) FROM sqlite_master;"), CultureInfo.InvariantCulture) > 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WarnUnlessWal(SqliteConnection connection)
    {
        var mode = Convert.ToString(Scalar(connection, null, "PRAGMA journal_mode;"), CultureInfo.InvariantCulture);
        if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase) && Interlocked.Exchange(ref _journalModeWarned, 1) == 0)
        {
            _logger.LogWarning("{File} is in journal mode {Mode}, not WAL: readers wait for writers. Is it on a network drive?", FilePath, mode);
        }
    }
}
