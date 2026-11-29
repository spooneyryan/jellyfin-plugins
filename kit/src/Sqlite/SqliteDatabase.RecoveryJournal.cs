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
    private void WriteJournal(SqliteRecoveryJournalEntry entry) => SqliteRecoveryJournal.Write(RecoveryJournalPath, entry);

    // Reads the journal (SqliteRecoveryJournal.Read: only the database's own files and a quarantine folder's name). An
    // earlier recovery's entry it leaves out (malformed, or nested deeper than eight) is said with the folder it names,
    // since what that recovery moved may still be there.
    private SqliteRecoveryJournalEntry? ReadJournal(out string? error)
    {
        var entry = SqliteRecoveryJournal.Read(RecoveryJournalPath, Path.GetFileName(FilePath), out error, out var dropped);
        foreach (var note in dropped)
        {
            _logger.LogWarning(
                "The journal {Journal} holds {Dropped}: it is left out and nothing it names is moved back; what that recovery moved may still be in that folder next to {File}, to be put back by hand with the server stopped",
                RecoveryJournalPath,
                note,
                FilePath);
        }

        return entry;
    }

    // Once a recovery is put back: the earlier recovery's journal is the journal again, or there is none.
    private void RestoreEarlierJournal(SqliteRecoveryJournalEntry? earlier)
    {
        if (earlier is null)
        {
            File.Delete(RecoveryJournalPath);
        }
        else
        {
            WriteJournal(earlier);
        }
    }

    // The journal of an earlier recovery whose put back couldn't finish, to keep inside the new one's (Earlier). One that
    // can't be read is set aside first, so the new journal never takes its place unseen.
    private SqliteRecoveryJournalEntry? EarlierJournal()
    {
        if (!File.Exists(RecoveryJournalPath))
        {
            return null;
        }

        var entry = ReadJournal(out var error);
        if (entry is null && error is not null)
        {
            SetAsideUnreadableJournal(error);
        }

        return entry;
    }

    private void SetAsideUnreadableJournal(string error)
    {
        var aside = RecoveryJournalPath + ".unreadable-" + Timestamp();
        try
        {
            File.Move(RecoveryJournalPath, aside, overwrite: true);
            _logger.LogWarning("The journal {Journal} of a recovery that didn't finish can't be read ({Error}); it was set aside as {Aside}", RecoveryJournalPath, error, Path.GetFileName(aside));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "The journal {Journal} of a recovery that didn't finish can't be read ({Error}), nor set aside", RecoveryJournalPath, error);
        }
    }

    // A stuck state's problem, for the recovery an admin starts from it: why, and where what was moved aside is.
    private static string StuckProblem(string reason, string folder) => reason + "; what was moved aside is in " + folder;

    // At open, before anything else looks at the files: a recovery the process before didn't finish (the server stopped
    // or was killed during it, or its put back couldn't finish) left its journal. What it moved goes back first: at a
    // restart nothing holds the files. What it put in the database's place goes only when it is that file, byte for
    // byte (the size and SHA-256 the journal recorded before the rename): a copy of a snapshot that is still in
    // snapshots/, or a new empty database, which no member wrote to (the journal goes before the recovery's state is
    // published, and the recovery's own upgrade holds its checkpoints). Then the open goes on as usual, so a damaged
    // database is restored again and its banner names the new folder. If something else is in the database's place (a
    // folder, a file that isn't a readable database), or a move fails, the database is ReadOnlyCorrupt and treated as
    // missing, the banner naming the folder: never a new empty database beside the data, never a snapshot restored over
    // it without an admin; the journal stays, and the next open tries again. A readable database that isn't the one the
    // recovery put there (an admin's own copy, put back by hand) is opened as it is, the folder kept: what an admin's
    // recovery refuses with "restart the server to use it", the restart opens; the journal then stays as
    // the lasting record of what is in the folder, and Notice names the folder (Diagnostics, the settings page's
    // banner) at every open until the folder is gone (a Warning alone, once, would not be enough). An earlier
    // recovery's journal kept inside it goes back next. A folder the journal names that can't be read (no permission, a
    // file in its place) is no "nothing to put back": the database stays read-only, and the banner says so. One that
    // can't be read: with no database in place, the same read-only state (where its files went isn't known); with one
    // in place, it is set aside and the database opened as usual. Returns the read-only state, or null when the open
    // goes on.
    private OpenState? ResumeInterruptedRecovery()
    {
        if (!File.Exists(RecoveryJournalPath))
        {
            return null;
        }

        var current = ReadJournal(out var error);
        if (current is null)
        {
            if (error is null)
            {
                return null;
            }

            if (File.Exists(FilePath))
            {
                _logger.LogWarning("{File} is in place, so it is opened as it is; what the recovery that didn't finish moved may be in a quarantine folder next to it", FilePath);
                SetAsideUnreadableJournal(error);
                return null;
            }

            _logger.LogError("A recovery of {File} didn't finish and its journal {Journal} can't be read ({Error}), while the database isn't there: it is read-only and nothing creates it until an admin acts", FilePath, RecoveryJournalPath, error);
            return new OpenState(SqliteDatabaseStatus.ReadOnlyCorrupt, null, null, null, SqliteMessages.UnreadableRecoveryJournal(Path.GetFileName(RecoveryJournalPath)), true, "a recovery didn't finish and its journal can't be read", Missing: true);
        }

        while (true)
        {
            if (PutBackFromJournal(current, out var keptAside) is { } obstacle)
            {
                return StuckAtOpen(current, obstacle);
            }

            if (keptAside is { } kept)
            {
                // Someone else's readable database is in place and the recovery's files wait in their folder: the journal
                // stays (an earlier one inside it too, next once this one's folder is dealt with) and Notice names the folder.
                _keptAside = kept;
                return null;
            }

            var next = current.Earlier;
            try
            {
                RestoreEarlierJournal(next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not update {Journal}; the next open finds what it names back in place", RecoveryJournalPath);
            }

            if (next is null)
            {
                return null;
            }

            current = next;
        }
    }

    // One journal's put back at open: what the recovery put in the database's place goes when it is that file, then
    // what is still in the folder comes back (MoveBack) and the folder goes. Someone else's file in the database's
    // place that reads as a database (an admin's own copy, put back by hand) is opened as it is, the folder kept as it
    // is: what an admin's recovery refused, saying a restart opens it, the restart opens (keptAside: the
    // journal stays). What is in the folder is read from its listing: a folder that can't be listed (no permission, a
    // file in its place) is an obstacle, never "nothing in it" (File.Exists is false for a file it may not see). A -wal
    // or -shm in the folder without its database (an admin took the database out of the folder by hand) never goes
    // back: beside any database SQLite would replay the damaged one's log into it (in a repro the admin's database went
    // from 0 rows to 7, quick_check still passing). What the recovery put in the place is deleted as usual and the log
    // files stay where they are (an ordinary quarantine folder then, and the open goes on as for a missing database);
    // someone else's readable database in the place is used as it is, the journal kept, and Notice says to delete or
    // move the whole folder. Returns null when the open goes on, else why not.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? PutBackFromJournal(SqliteRecoveryJournalEntry entry, out KeptAsideFolder? keptAside)
    {
        keptAside = null;
        var folderPath = entry.Folder is null ? null : Path.Combine(Folder, entry.Folder);
        List<string> inFolder;
        try
        {
            inFolder = folderPath is null ? [] : ListJournalFolder(folderPath, entry.Files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "the folder couldn't be read (" + ex.Message + ")";
        }

        var databaseInFolder = inFolder.Any(IsDatabaseName);
        var ours = entry.Placed is { } placed && SqliteRecoveryJournal.Matches(FilePath, placed);
        var logFilesAlone = inFolder.Count > 0 && !databaseInFolder;
        if (ours && (inFolder.Count == 0 || databaseInFolder || logFilesAlone))
        {
            try
            {
                SqliteFiles.DeleteWithSidecars(FilePath);
                _logger.LogInformation("Deleted what the recovery of {File} that didn't finish had put in its place (the snapshot {Snapshot}'s copy, or a new empty database: {Size} bytes, its SHA-256 as recorded)", FilePath, entry.Snapshot ?? "(none)", entry.Placed!.Size);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "what it had put in the database's place couldn't be deleted (" + ex.Message + ")";
            }
        }
        else if ((databaseInFolder || logFilesAlone) && File.Exists(FilePath))
        {
            bool readable;
            try
            {
                readable = ReadsAsADatabase();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                return "another file is in the database's place, and it couldn't be checked (" + ex.Message + ")";
            }

            if (!readable)
            {
                return "another file, which isn't a readable database, is in the database's place";
            }

            if (logFilesAlone)
            {
                _logger.LogWarning(
                    "The recovery of {File} begun {Utc} UTC didn't finish, a readable database that isn't the one it put there is in its place now (put back by hand), and {Folder} holds the damaged database's {Files} without the database itself: they stay there, never next to a database, and the one in place is opened as it is; Diagnostics and the settings page say so until that folder is deleted or moved",
                    FilePath,
                    entry.Utc,
                    folderPath,
                    string.Join(", ", inFolder));
            }
            else
            {
                _logger.LogWarning(
                    "The recovery of {File} begun {Utc} UTC didn't finish, and a readable database that isn't the one it put there is in its place now (put back by hand): it is opened as it is, and what the recovery had moved stays in {Folder} ({Files}); Diagnostics and the settings page say so until that folder is deleted or moved",
                    FilePath,
                    entry.Utc,
                    folderPath,
                    string.Join(", ", inFolder));
            }

            keptAside = new KeptAsideFolder(entry.Folder!, logFilesAlone);
            return null;
        }

        if (logFilesAlone)
        {
            // Only the damaged database's log files are left, and nothing of the recovery's is in the place (deleted above, or
            // nothing there): they stay in their folder, an ordinary quarantine folder now, and the open goes on as for a
            // missing database.
            _logger.LogWarning(
                "The recovery of {File} begun {Utc} UTC didn't finish, and {Folder} holds the damaged database's {Files} without the database itself (taken out of the folder by hand): they stay there, never next to a database, and the open goes on as for a missing database",
                FilePath,
                entry.Utc,
                folderPath,
                string.Join(", ", inFolder));
            return null;
        }

        if (inFolder.Count > 0)
        {
            if (MoveBack(folderPath!, inFolder) is { } why)
            {
                return why;
            }

            RemoveQuarantineFolder(folderPath!);
        }
        else if (folderPath is not null && Directory.Exists(folderPath))
        {
            // Nothing of it is in the folder: nothing had been moved yet, or all of it is back.
            RemoveQuarantineFolder(folderPath);
        }

        _logger.LogWarning(
            "The recovery of {File} begun {Utc} UTC ({Step}) didn't finish; what it had moved aside ({Files}) is back in place, and the database is opened as usual",
            FilePath,
            entry.Utc,
            entry.Step,
            inFolder.Count == 0 ? "nothing" : entry.Folder + ": " + string.Join(", ", inFolder));
        return null;
    }

    // The files a journal names that are in its folder, from the folder's own listing: none when there is no such folder.
    // IOException when a file is in the folder's place, or when the data folder lists the folder but it can't be looked at
    // (Directory.Exists is false then too); the listing's own exception when it can't be listed.
    private List<string> ListJournalFolder(string folderPath, IReadOnlyList<string> names)
    {
        if (!Directory.Exists(folderPath))
        {
            if (File.Exists(folderPath))
            {
                throw new IOException("a file is in its place");
            }

            if (Directory.EnumerateFileSystemEntries(Folder, Path.GetFileName(folderPath)).Any())
            {
                throw new IOException("it is there but can't be looked at");
            }

            return [];
        }

        RecoveryStepFault?.Invoke("resume:list");
        var present = Directory.EnumerateFiles(folderPath).Select(p => Path.GetFileName(p)).ToHashSet(StringComparer.Ordinal);
        return names.Where(present.Contains).ToList();
    }

    // The open's read-only state while what a recovery that didn't finish moved can't be put back.
    private OpenState StuckAtOpen(SqliteRecoveryJournalEntry entry, string obstacle)
    {
        var folder = entry.Folder ?? string.Empty;
        _logger.LogError(
            "The recovery of {File} begun {Utc} UTC didn't finish, and what it moved into {Folder} couldn't be put back: {Obstacle}. The database is read-only and nothing creates it until that is put back by hand with the server stopped, or an admin restores a snapshot or starts empty; the next start tries again",
            FilePath,
            entry.Utc,
            Path.Combine(Folder, folder),
            obstacle);
        var what = (entry.Damaged ? "The data failed its integrity check (" : "The data wasn't there (") + entry.Reason + "). ";
        return new OpenState(
            SqliteDatabaseStatus.ReadOnlyCorrupt,
            null,
            null,
            null,
            what + SqliteMessages.RecoveryNotPutBack(entry.Failure ?? SqliteMessages.InterruptedRecovery, folder),
            true,
            StuckProblem(entry.Reason, folder),
            Missing: true);
    }

    // At every open: what the process before left half done: a snapshot's copy, or a new empty database, a recovery
    // made and didn't rename into place; the copy of the database an admin's recovery checks first; each with its
    // sidecars; and the journal's own temporary file. All of them are ours and hold nothing that isn't elsewhere (in a
    // snapshot, or in the database itself).
    private void DeleteLeftoversOfAStop()
    {
        foreach (var leftover in new[] { FilePath + RestoreTempSuffix, FilePath + RecheckSuffix })
        {
            if (File.Exists(leftover) || SqliteFiles.ListSidecars(leftover).Count > 0)
            {
                _logger.LogInformation("Deleted {Leftover}, which the process before left half done", leftover);
                TryDeleteWithSidecars(leftover);
            }
        }

        var journalTemp = RecoveryJournalPath + TempSuffix;
        try
        {
            File.Delete(journalTemp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not delete {Path}", journalTemp);
        }
    }
}
