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
    // quick_check at run time. Damage makes the database ReadOnlyCorrupt; a check that couldn't read part of the file (a
    // line naming an I/O error, or an error other than SQLITE_CORRUPT/SQLITE_NOTADB) says nothing about the data: it is
    // logged and the next maintenance checks again, with no banner.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqliteCheckResult QuickCheckCore(OpenState state)
    {
        if (state.Missing)
        {
            return _lastQuickCheck = new SqliteCheckResult(SqliteCheckResult.QuickCheck, UtcNow(), false, [SqliteMessages.Missing]);
        }

        var check = CheckLiveFile(SqliteCheckResult.QuickCheck);
        _lastQuickCheck = check;
        if (check.IsInconclusive)
        {
            _logger.LogWarning("The quick_check of {File} couldn't read part of the file ({Error}); nothing was changed, and the next maintenance checks again", FilePath, check.IoError);
        }
        else if (!check.Ok)
        {
            MarkCorrupt("quick_check: " + check.Summary, null);
        }

        return check;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqliteCheckResult RunCheck(SqliteConnection connection, string kind)
    {
        var lines = new List<string>();
        using (var command = CreateCommand(connection, null, string.Create(CultureInfo.InvariantCulture, $"PRAGMA {kind}({CheckLines});")))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                lines.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
            }
        }

        return new SqliteCheckResult(kind, UtcNow(), lines.Count == 1 && string.Equals(lines[0], "ok", StringComparison.Ordinal), lines);
    }

    // A check of the live database inside the gate, on a read-only connection of its own: a pooled connection keeps its
    // page cache while the WAL index is unchanged, so damage written to the file from outside (a bad sector, a stray
    // write) was hidden from quick_check and from the snapshot's BackupDatabase. Read-only, it never checkpoints; an
    // error that stops the check is a failed one (inconclusive when it isn't corruption).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqliteCheckResult CheckLiveFile(string kind)
    {
        EnterShared();
        try
        {
            HoldCorruptGuardIfDamaged();
            using var connection = OpenConnection(FileConnectionString(FilePath, readOnly: true), ReadOnlyPragmas);
            return RunCheck(connection, kind);
        }
        catch (SqliteException ex)
        {
            return new SqliteCheckResult(kind, UtcNow(), false, [DescribeSqliteError(ex)]);
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    // integrity_check, read-only and unpooled (a DELETE-mode file then leaves nothing beside it): on a snapshot or its
    // copy, and the second check of the live database at open. An error that stops the check is a failed check; one other
    // than SQLITE_CORRUPT or SQLITE_NOTADB (locked, I/O, full) is inconclusive (SqliteCheckResult.IsInconclusive).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqliteCheckResult CheckFile(string path)
    {
        try
        {
            using var connection = OpenConnection(FileConnectionString(path, readOnly: true), null);
            return RunCheck(connection, SqliteCheckResult.IntegrityCheck);
        }
        catch (SqliteException ex)
        {
            return new SqliteCheckResult(SqliteCheckResult.IntegrityCheck, UtcNow(), false, [DescribeSqliteError(ex)]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool WriteSnapshotCore(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        DeleteStaleTempFiles(directory);
        var temp = path + TempSuffix;

        EnterShared();
        try
        {
            using var source = OpenConnection(PooledConnectionString(), WritablePragmas);
            using var destination = OpenConnection(FileConnectionString(temp, readOnly: false), null);
            source.BackupDatabase(destination);

            // A backup of a WAL database is a WAL file; one in rollback mode is a single self-contained file.
            Scalar(destination, null, "PRAGMA journal_mode=DELETE;");
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            TryDeleteWithSidecars(temp);
            MarkCorrupt(DescribeSqliteError(ex), ex);
            return false;
        }
        catch (SqliteException ex)
        {
            TryDeleteWithSidecars(temp);
            _logger.LogError(ex, "Could not write the snapshot {Snapshot} of {File}", path, FilePath);
            return false;
        }
        finally
        {
            _gate.ExitReadLock();
        }

        var check = CheckFile(temp);
        if (check.IsInconclusive)
        {
            // The copy couldn't be read back (a virus scanner, a full disk): that says nothing about the live database.
            TryDeleteWithSidecars(temp);
            _logger.LogError(
                "The new snapshot {Snapshot} of {File} couldn't be checked ({Error}); it was deleted and the earlier snapshots are kept",
                Path.GetFileName(path),
                FilePath,
                check.IoError);
            return false;
        }

        if (!check.Ok)
        {
            TryDeleteWithSidecars(temp);
            _logger.LogError(
                "The new snapshot {Snapshot} of {File} failed its integrity check ({Check}); it was deleted and the earlier snapshots are kept. The live database is checked next",
                Path.GetFileName(path),
                FilePath,
                check.Summary);

            // While the database is being opened (a pre-upgrade snapshot) there is no state yet and its check just passed.
            if (_state is { } state)
            {
                QuickCheckCore(state);
            }

            return false;
        }

        File.Move(temp, path);
        return true;
    }

    // Under the writer lock, before an admin's recovery moves anything (as the JSON store's ThrowIfReadableFileInPlace
    // does): the status says what was found, at open or since (damaged, or missing), and the recovery would quarantine
    // whatever is in place as damaged, then start empty or restore an older snapshot over it. So the database in place
    // is checked again as a restart's open would find it: the file with its -wal and -journal as they are (the -shm
    // left out; SQLite rebuilds the index from the -wal), copied beside it and checked there, so that no connection of
    // ours opens the files in place (none checkpoints into them, rolls a journal back or makes a -shm beside them). One
    // that passes integrity_check and holds a schema, at any version (a good copy an admin put back while the server
    // runs, or damage found at run time that was a read that failed), is refused with 409: a restart opens it the usual
    // way. Damaged, empty, or no database at all: the recovery goes on. One that can't be read just now: 503, nothing
    // moved (moving it would quarantine a file nobody checked). The copies are made outside the gate, so reads go on
    // meanwhile: while the database is ReadOnlyCorrupt no connection of ours writes or checkpoints (reads use read-only
    // connections and the guard, writes and snapshots are refused, and this holds the writer lock), so only another
    // program writing to the files could change them between two copies. The -wal is copied before the database for
    // that case: a checkpoint between the two then finds its frames in both, which replay to the same pages, where the
    // database copied first would miss them and the -wal copied after a reset hold frames of a later state, which can
    // make a good file look damaged. The copy and its integrity_check run in the admin's request, under the writer
    // lock: seconds for User Ratings' sizes, and nothing waits for them but another admin's recovery or restore (writes
    // are refused while the database is damaged, reads go on).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowIfReadableDatabaseInPlace()
    {
        bool readable;
        try
        {
            readable = ReadsAsADatabase();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            _logger.LogWarning(ex, "Did not recover {File}: the database in place couldn't be checked again before anything was moved; nothing was changed", FilePath);
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.RecheckFailed, ex);
        }

        if (readable)
        {
            _logger.LogWarning(
                "An admin's recovery of {File} was refused: the database in place passes integrity_check now (put back while the server runs, or the damage found was a read that failed), so nothing was moved; restart the server to use it",
                FilePath);
            throw PluginException.Conflict(StoreMessages.ReadableFileInPlace(Path.GetFileName(FilePath)));
        }
    }

    // Whether the database in place reads as a restart's open would find it (ThrowIfReadableDatabaseInPlace; at open, a file
    // in the place of one a recovery that didn't finish moved aside): the file with its -wal and -journal as they are,
    // copied beside it and checked there, so no connection of ours opens the files in place. True when it passes
    // integrity_check and holds a schema, at any version; false when it is damaged, empty, not a SQLite database, or
    // missing. Throws IOException, UnauthorizedAccessException or SqliteException when it can't be read just now.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ReadsAsADatabase()
    {
        if (!File.Exists(FilePath))
        {
            return false;
        }

        var copy = FilePath + RecheckSuffix;
        try
        {
            SqliteFiles.DeleteWithSidecars(copy);
            if (File.Exists(FilePath + "-wal"))
            {
                CopyAsFound(FilePath + "-wal", copy + "-wal");
            }

            RecoveryStepFault?.Invoke("recheck");
            CopyAsFound(FilePath, copy);
            if (File.Exists(FilePath + "-journal"))
            {
                CopyAsFound(FilePath + "-journal", copy + "-journal");
            }

            if (!SqliteFiles.TryReadHeader(copy, out var header))
            {
                throw new IOException("The copy " + copy + " couldn't be read.");
            }

            if (header is null)
            {
                // Empty, or not a SQLite database: nothing a restart would open as data.
                return false;
            }

            using var connection = OpenConnection(FileConnectionString(copy, readOnly: false), null);
            var check = RunCheck(connection, SqliteCheckResult.IntegrityCheck);
            if (check.IsInconclusive)
            {
                throw new IOException("integrity_check couldn't read part of the copy (" + check.IoError + ")");
            }

            return check.Ok
                && (ReadUserVersion(connection, null) != 0 || Convert.ToInt64(Scalar(connection, null, "SELECT COUNT(*) FROM sqlite_master;"), CultureInfo.InvariantCulture) != 0);
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            // Damaged as found.
            _logger.LogDebug(ex, "{File} is damaged as found", FilePath);
            return false;
        }
        finally
        {
            TryDeleteWithSidecars(copy);
        }
    }

    // Copies a file as it is, with read, write and delete sharing, so a connection holding it (the damaged database's
    // guard) neither blocks the copy nor sees anything change.
    private static void CopyAsFound(string from, string to)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(target);
    }

    // A snapshot killed half-way leaves <name>.db.tmp; only snapshots of this database, never anything else.
    private void DeleteStaleTempFiles(string directory)
    {
        foreach (var stale in Directory.EnumerateFiles(directory, StoreName + "-*" + Extension + TempSuffix))
        {
            TryDeleteWithSidecars(stale);
        }
    }

    private void TryDeleteWithSidecars(string path)
    {
        try
        {
            SqliteFiles.DeleteWithSidecars(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete {Path}", path);
        }
    }
}
