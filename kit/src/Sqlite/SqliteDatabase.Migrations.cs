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
    // Runs every step above fromVersion in one transaction. Returns null on success, else the status message;
    // the transaction is rolled back, so the database and its user_version are unchanged. holdCheckpoints: no automatic
    // checkpoint on this connection, so a large upgrade's frames stay in the -wal and the database file isn't written (a
    // recovery's open, while its journal holds the file's identity).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? Migrate(int fromVersion, bool holdCheckpoints = false)
    {
        var pending = _migrations.Where(m => m.Version > fromVersion).ToList();
        var rebuild = pending.Any(m => m.RequiresRebuild);
        var step = pending[0];

        // Unpooled: a rebuild turns foreign keys off, and a pooled connection would hand that to the next user.
        using var connection = OpenConnection(UnpooledConnectionString(), WritablePragmas);
        try
        {
            if (holdCheckpoints)
            {
                Execute(connection, null, "PRAGMA wal_autocheckpoint=0;");
            }

            if (rebuild)
            {
                // Before BEGIN: inside a transaction PRAGMA foreign_keys does nothing (sqlite.org/foreignkeys.html §2).
                Execute(connection, null, "PRAGMA foreign_keys=OFF;");
            }

            using var transaction = connection.BeginTransaction();
            if (rebuild && Convert.ToInt64(Scalar(connection, transaction, "PRAGMA foreign_keys;"), CultureInfo.InvariantCulture) != 0)
            {
                throw new InvalidOperationException("Foreign keys are still on inside the upgrade's transaction, so a table rebuild would delete child rows.");
            }

            foreach (var migration in pending)
            {
                step = migration;
                Execute(connection, transaction, migration.Sql);
            }

            if (rebuild)
            {
                var violations = ForeignKeyViolations(connection, transaction);
                if (violations.Count > 0)
                {
                    throw new InvalidOperationException(string.Create(
                        CultureInfo.InvariantCulture,
                        $"PRAGMA foreign_key_check found {violations.Count} rows that break a foreign key after the rebuild: {string.Join("; ", violations.Take(5))}."));
                }
            }

            Execute(connection, transaction, string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {CurrentVersion};"));
            transaction.Commit();
            if (pending.FirstOrDefault(m => m.VacuumAfter) is { } vacuum)
            {
                Vacuum(connection, vacuum, holdCheckpoints);
            }

            return null;
        }
        catch (SqliteException ex) when (IsBusy(ex))
        {
            // Another connection held the database: nothing failed and nothing changed, so the upgrade is tried again at the
            // next use instead of leaving the data read-only as a failed upgrade until a restart.
            _logger.LogWarning(
                "Did not upgrade {File} from schema {From} to {To} just now: another connection kept it locked ({Error}); nothing was changed, and it is tried again",
                FilePath,
                fromVersion,
                CurrentVersion,
                DescribeSqliteError(ex));
            throw new RetryLaterException("Another connection kept " + FilePath + " locked during its upgrade (" + ex.Message + "); nothing was changed, and it is tried again at the next use")
            {
                PublicMessage = SqliteMessages.Busy
            };
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            _logger.LogError(
                ex,
                "Could not upgrade {File} from schema {From} to {To}: the step to version {Step} ({Name}) failed; everything was rolled back and the data is read-only",
                FilePath,
                fromVersion,
                CurrentVersion,
                step.Version,
                step.Name);
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Stored data couldn't be upgraded from schema {fromVersion} to {CurrentVersion}: the step to version {step.Version} ({step.Name}) failed, so nothing was changed. Install the previous plugin version or restore an export.");
        }
        finally
        {
            if (rebuild)
            {
                try
                {
                    Execute(connection, null, "PRAGMA foreign_keys=ON;");
                }
                catch (SqliteException ex)
                {
                    _logger.LogDebug(ex, "Could not turn foreign keys on again on the upgrade's own connection to {File}", FilePath);
                }
            }
        }
    }

    // A step's VACUUM after the upgrade committed (SqliteMigration.VacuumAfter): the file is rebuilt with only what is
    // live, so what earlier deletes left in free space is gone, then the -wal is checkpointed and cut (not while a
    // recovery holds its frames there). Best effort: the upgrade stands. The marker (VacuumPendingPath) is written
    // first and deleted once the VACUUM succeeds, so one that fails (a full disk: it needs room for a copy) is a
    // Warning and is tried again at the next open (RetryPendingVacuum).
    private void Vacuum(SqliteConnection connection, SqliteMigration step, bool holdCheckpoints)
    {
        var what = string.Create(CultureInfo.InvariantCulture, $"the upgrade's step to version {step.Version} ({step.Name})");
        WriteVacuumPending(what);
        try
        {
            VacuumFault?.Invoke();
            Execute(connection, null, "VACUUM;");
            if (!holdCheckpoints)
            {
                Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
            }

            DeleteVacuumPending();
            _logger.LogInformation("Vacuumed {File} after {What}", FilePath, what);
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(
                "The upgrade of {File} to version {Step} ({Name}) is done, but its VACUUM failed ({Error}); what earlier deletes left in the file's free space stays until it is reused or the VACUUM succeeds: it is tried again at the next start",
                FilePath,
                step.Version,
                step.Name,
                DescribeSqliteError(ex));
        }
    }

    // A VacuumAfter step's VACUUM that failed at an earlier open, tried again on a connection of its own (at open, in
    // OpenChecked). One that fails again is a Warning and stays pending; the database opens either way.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RetryPendingVacuum()
    {
        string what;
        try
        {
            what = File.ReadAllText(VacuumPendingPath).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            what = "an earlier upgrade";
        }

        try
        {
            using var connection = OpenConnection(UnpooledConnectionString(), WritablePragmas);
            VacuumFault?.Invoke();
            Execute(connection, null, "VACUUM;");
            Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
            DeleteVacuumPending();
            _logger.LogInformation("Vacuumed {File}: the VACUUM after {What}, which failed before, is done now", FilePath, what);
        }
        catch (SqliteException ex) when (!IsCorruption(ex))
        {
            _logger.LogWarning(
                "The VACUUM of {File} after {What} failed again ({Error}); what earlier deletes left in the file's free space stays, and it is tried again at the next start",
                FilePath,
                what,
                DescribeSqliteError(ex));
        }
    }

    private void WriteVacuumPending(string what)
    {
        try
        {
            File.WriteAllText(VacuumPendingPath, what + " (" + UtcNow().ToString("O", CultureInfo.InvariantCulture) + ")");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not write {Marker}; a VACUUM that fails now isn't tried again", VacuumPendingPath);
        }
    }

    private void DeleteVacuumPending()
    {
        try
        {
            File.Delete(VacuumPendingPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not delete {Marker}; the next open runs the VACUUM again", VacuumPendingPath);
        }
    }
}
