using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kit.Storage;

internal sealed partial class JsonDocumentStore<TDoc>
    where TDoc : class, IVersionedDocument
{
    // The snapshots a restore at load tries, daily and pre-operation ones, newest first; but after a restore, the ones
    // taken since come first, then the restored one, then the rest: the "restore" pre-operation snapshot taken just
    // before a restore holds the state that was replaced (the SQLite database's order). Snapshots whose names are dated
    // more than SnapshotRotation.FutureTolerance after now come last, in the same order (future): the clock was wrong
    // when they were taken, or is wrong now, so their names say nothing about how new their data is.
    private List<StoreSnapshot> RecoveryCandidates(DateTime nowUtc, out List<StoreSnapshot> future)
    {
        var all = SnapshotRotation.ListNewestFirst(SnapshotDirectory, StoreName, ".json");
        if (all.Count > 0 && ReadLastRestore() is { } last)
        {
            all = SnapshotRotation.AfterLastRestore(all, last);
        }

        future = all.Where(s => SnapshotRotation.IsFutureDated(s, nowUtc)).ToList();
        return future.Count == 0 ? all : all.Where(s => !SnapshotRotation.IsFutureDated(s, nowUtc)).Concat(future).ToList();
    }

    // Runs under _loadLock, when neither the file nor its .bak gave the data (as for the SQLite database): deleted by
    // hand, a manual restore half done, a backup of snapshots/ alone put back, or a file that can't be read. Reads
    // only. reason says what happened. The first snapshot that reads and holds data (RecoveryCandidates' order) is
    // chosen, its document upgraded to the current version. Snapshots of the empty document, or with no bytes or white
    // space only, hold no data, so a fresh install that took snapshots before its first write still starts empty. Those
    // that may hold data but can't be used (a newer schema, unreadable, no permission to read them) are Unusable. A
    // snapshot that can't be read just now (in use) throws SnapshotUnavailableException: nothing is decided, Load
    // answers 503, and the next use tries again.
    private SnapshotChoice ChooseSnapshot(string reason)
    {
        var candidates = RecoveryCandidates(_timeProvider.GetUtcNow().UtcDateTime, out var future);
        var passed = new List<string>();
        var unusable = new List<string>();
        var noData = new List<string>();
        if (candidates.Count == 0)
        {
            return new SnapshotChoice(null, null, 0, passed, unusable, noData, future, 0);
        }

        var empty = JsonSerializer.SerializeToNode(CreateEmpty(), SerializerOptions);
        foreach (var candidate in candidates)
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(candidate.Path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Deleted since it was listed.
                continue;
            }
            catch (UnauthorizedAccessException ex)
            {
                // No permission to read it: unlike a lock, trying again at every use won't change that, so it is passed
                // over like a snapshot that can't be read, and named in the banner.
                _logger.LogWarning(ex, "Could not read the snapshot {Snapshot} of {File}: no permission to read it, so it is passed over", candidate.Path, FilePath);
                unusable.Add(candidate.Name + " (no permission to read it)");
                passed.Add(unusable[^1]);
                continue;
            }
            catch (IOException ex)
            {
                // In use just now (a backup or another program has it open): never a reason to fall back to an older
                // snapshot, or to nothing.
                throw new SnapshotUnavailableException(candidate, reason, ex);
            }

            // No bytes, or white space only: as good as no snapshot.
            if (IsBlank(bytes))
            {
                noData.Add(candidate.Name);
                passed.Add(candidate.Name + " (holds no data)");
                continue;
            }

            var utf8 = JsonStoreFormat.SkipByteOrderMark(bytes);
            int version;
            TDoc document;
            try
            {
                version = JsonStoreFormat.ReadVersion(utf8) ?? 1;
                if (version > CurrentVersion)
                {
                    unusable.Add(string.Create(CultureInfo.InvariantCulture, $"{candidate.Name} (schema {version}, from a newer plugin version)"));
                    passed.Add(unusable[^1]);
                    continue;
                }

                document = Upgrade(ParseObject(utf8), version, PluginErrorKind.Conflict, "The snapshot " + candidate.Name);
            }
            catch (Exception ex) when (ex is JsonException or PluginException)
            {
                _logger.LogDebug(ex, "The snapshot {Snapshot} of {File} can't be restored", candidate.Name, FilePath);
                unusable.Add(candidate.Name + " (can't be read)");
                passed.Add(unusable[^1]);
                continue;
            }

            if (JsonNode.DeepEquals(JsonSerializer.SerializeToNode(document, SerializerOptions), empty))
            {
                noData.Add(candidate.Name);
                passed.Add(candidate.Name + " (holds no data)");
                continue;
            }

            return new SnapshotChoice(candidate, document, version, passed, unusable, noData, future, candidates.Count);
        }

        return new SnapshotChoice(null, null, 0, passed, unusable, noData, future, candidates.Count);
    }

    // ReadOnlyDataMissing: the file was missing or empty with no usable .bak, and snapshots that may hold the data exist but
    // none can be used. Nothing is written, and no snapshot is touched.
    private LoadedState DataMissing(string reason, SnapshotChoice choice)
    {
        var names = string.Join(", ", choice.Unusable);
        _logger.LogError(
            "{File}: {Reason}. Its snapshots may hold the data, but none of them could be restored ({Snapshots}); nothing was written and the data is read-only until {WayOut}",
            FilePath,
            reason,
            names,
            _recoveryPage ? "an admin restores a snapshot or starts empty, or a readable copy is put back and the server restarted" : "a readable copy is put back with the server stopped");
        return new LoadedState(
            CreateEmpty(),
            StoreStatus.ReadOnlyDataMissing,
            null,
            null,
            reason + ". Its snapshots may hold the data, but none of them could be restored: " + names + ". Nothing can be changed, and the snapshots are left as they are." + FutureNote(choice.Future)
                + (_recoveryPage ? " To go on, restore a snapshot that can be read (put one back in " + SnapshotDirectory + " first if you have one), or start empty, on the plugin's settings page; or stop" : " To go on, stop")
                + " the server, copy the snapshot you want over " + Path.GetFileName(FilePath)
                + " (or put back another readable copy of it), or install the plugin version that wrote them, and start the server again.",
            reason: reason);
    }

    // ReadOnlyDataUnreadable: the file, or the .bak beside a missing or empty file, holds something unreadable, and no
    // readable .bak or snapshot that holds data could take its place. The data may be in what couldn't be read, so the store
    // never starts empty on its own (the SQLite database's rule): what couldn't be read is left in place, nothing is
    // written, and no snapshot is touched, so the next start finds the same (it would find the file missing, and start
    // empty, had it been moved aside).
    private LoadedState DataUnreadable(string reason, Slot file, Slot backup, SnapshotChoice choice)
    {
        var snapshots = choice.Count == 0 ? "There is no snapshot of it."
            : choice.Unusable.Count > 0 ? "Its snapshots may hold the data, but none of them could be restored: " + string.Join(", ", choice.Unusable) + "."
            : "None of its snapshots holds any data: " + string.Join(", ", choice.NoData) + ".";
        var left = file.InPlace && backup.InPlace ? " the data file and its backup are left as they are"
            : file.InPlace ? " the data file is left as it is"
            : " its backup is left as it is";
        var name = Path.GetFileName(FilePath);
        var wayOut = !_recoveryPage
            ? " To go on, stop the server, put a readable copy of " + name + " back (or move what couldn't be read aside, to start empty), and start the server again."
            : (choice.Count == 0 ? " To go on, start empty on the plugin's settings page" : " To go on, restore one of the snapshots, or start empty, on the plugin's settings page")
                + " (what couldn't be read is then kept as " + name + ".corrupt-<time>); or stop the server, put a readable copy of " + name + " back, and start the server again.";
        _logger.LogError(
            file.Error ?? backup.Error,
            "{File}: {Reason}. {Snapshots} Nothing was changed, and the data is read-only until {WayOut}",
            FilePath,
            reason,
            snapshots,
            !_recoveryPage ? "a readable copy is put back, or what couldn't be read is moved aside, with the server stopped"
                : choice.Count == 0 ? "an admin starts empty, or a readable copy is put back and the server restarted"
                : "an admin restores a snapshot or starts empty, or a readable copy is put back and the server restarted");
        return new LoadedState(
            CreateEmpty(),
            StoreStatus.ReadOnlyDataUnreadable,
            null,
            null,
            reason + ". " + snapshots + " Nothing was changed:" + left + ", and the data is read-only." + FutureNote(choice.Future) + wayOut,
            reason: reason);
    }

    // " Dated later than now (...), so tried last: a, b." for a read-only banner, or nothing.
    private static string FutureNote(List<StoreSnapshot> future)
        => future.Count == 0 ? string.Empty : " Dated later than now (the clock is wrong now, or was when they were taken), so tried last: " + string.Join(", ", future.Select(s => s.Name)) + ".";

    // The same for a restore's banner: if the clock is wrong now (it moved back), they may be newer than the one restored.
    private static string RestoredFutureNote(List<StoreSnapshot> future)
        => future.Count == 0 ? string.Empty
            : " Dated later than now, so tried last: " + string.Join(", ", future.Select(s => s.Name)) + ". If the clock is wrong now rather than when they were taken, they may hold newer data than the snapshot restored: they are kept too, so restore the one you want on the plugin's settings page.";

    private LoadedState RestoredAtLoad(SnapshotChoice choice, string reason)
    {
        var snapshot = choice.Snapshot!;
        var version = choice.Version;
        var document = AfterRestoreAtLoad(choice.Document!, snapshot);
        try
        {
            // Saved at once, as an upgrade is. If that fails, the restored data is still served, the next write saves it,
            // and a restart before then restores it again.
            Commit(document);
        }
        catch (PluginException)
        {
            // Commit logged the failure.
        }

        RememberRestore(snapshot);
        _logger.LogWarning(
            "Restored {File} from the snapshot {Snapshot} taken {SnapshotUtc} UTC (schema {Version}): {Reason}. Changes made after the snapshot are missing; the earlier snapshots, daily and pre-operation, are kept until one of them is restored or {Marker} is deleted",
            FilePath,
            snapshot.Name,
            snapshot.Utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            version,
            reason,
            Path.GetFileName(KeepSnapshotsMarkerPath));
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"{reason}, so the data was restored from the snapshot {snapshot.Name} taken {snapshot.Utc:yyyy-MM-dd HH:mm} UTC; changes made after it are missing. The earlier snapshots, daily and pre-operation, are kept until you restore one of them (or delete {Path.GetFileName(KeepSnapshotsMarkerPath)}).");
        if (choice.Passed.Count > 0)
        {
            message += " Passed over first: " + string.Join(", ", choice.Passed) + ".";
        }

        return new LoadedState(document, StoreStatus.RestoredFromSnapshot, version, version < CurrentVersion ? version : null, message + RestoredFutureNote(choice.Future));
    }

    // An admin's chosen snapshot (RecoverAsync), read and checked: 404 gone, 409 unusable, 503 in use just now.
    private (int Version, TDoc Document) ReadForRecovery(StoreSnapshot snapshot)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(snapshot.Path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw PluginException.NotFound("No snapshot of this data has that name.");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Could not read the snapshot {Snapshot} to restore {File}: no permission to read it", snapshot.Path, FilePath);
            throw PluginException.Conflict("The snapshot " + snapshot.Name + " can't be restored: the server has no permission to read it.");
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Could not read the snapshot {Snapshot} to restore {File} just now", snapshot.Path, FilePath);
            throw new PluginException(PluginErrorKind.Unavailable, "The snapshot " + snapshot.Name + " couldn't be read just now; try again in a moment. The server log has the details.", ex);
        }

        if (IsBlank(bytes))
        {
            throw PluginException.Conflict("The snapshot " + snapshot.Name + " holds no data. To start over, start empty instead.");
        }

        try
        {
            var utf8 = JsonStoreFormat.SkipByteOrderMark(bytes);
            var version = JsonStoreFormat.ReadVersion(utf8) ?? 1;
            return (version, Upgrade(ParseObject(utf8), version, PluginErrorKind.Conflict, "The snapshot " + snapshot.Name));
        }
        catch (JsonException ex)
        {
            throw PluginException.Conflict("The snapshot " + snapshot.Name + " couldn't be read: " + ex.Message);
        }
    }

    // A snapshot read and upgraded to the current version, as a restore takes it.
    private async Task<(StoreSnapshot Snapshot, int Version, TDoc Document)> ReadSnapshotFileAsync(string directory, string name, CancellationToken cancellationToken)
    {
        var snapshot = FindSnapshot(directory, name);

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(snapshot.Path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not read the snapshot {Snapshot}", snapshot.Path);
            throw new PluginException(PluginErrorKind.Unavailable, "The snapshot couldn't be read. The server log has the details.", ex);
        }

        try
        {
            var utf8 = JsonStoreFormat.SkipByteOrderMark(bytes);
            var version = JsonStoreFormat.ReadVersion(utf8) ?? 1;
            return (snapshot, version, Upgrade(ParseObject(utf8), version, PluginErrorKind.Conflict, "The snapshot " + snapshot.Name));
        }
        catch (JsonException ex)
        {
            throw PluginException.Conflict("The snapshot " + snapshot.Name + " couldn't be read: " + ex.Message);
        }
    }

    // A daily or pre-operation snapshot of this store by its file name (any case), or 404; anything else, a path included,
    // isn't one.
    private StoreSnapshot FindSnapshot(string directory, string? name)
        => SnapshotRotation.List(directory, StoreName, ".json")
            .Concat(SnapshotRotation.ListPreOp(directory, StoreName, ".json"))
            .FirstOrDefault(s => string.Equals(s.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw PluginException.NotFound("No snapshot of this data has that name.");

    // Runs under _loadLock, for an admin's recovery, before anything is moved: the status says what was found at load,
    // so the file and its .bak are read again. One that reads now (a readable copy put back while the server runs, at
    // any schema version) is refused with 409: the recovery would move it aside as unreadable and start empty or
    // restore an older snapshot over it. A restart loads it the usual way, the .bak and version rules included, which
    // loading it here would have to repeat. One that can't be opened just now isn't refused: moving it fails the same
    // way, and the recovery answers 503 with nothing changed.
    private void ThrowIfReadableFileInPlace()
    {
        foreach (var path in new[] { FilePath, _backupPath })
        {
            byte[] bytes;
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                bytes = File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not read {Path} again before an admin's recovery of {File}", path, FilePath);
                continue;
            }

            if (IsBlank(bytes) || Parse(bytes).Error is not null)
            {
                continue;
            }

            _logger.LogWarning(
                "An admin's recovery of {File} was refused: {Path} can be read now (put back while the server runs?), so nothing was moved; restart the server to use it",
                FilePath,
                path);
            throw PluginException.Conflict(StoreMessages.ReadableFileInPlace(Path.GetFileName(path)));
        }
    }

    // Runs under _loadLock, for an admin's recovery: the document is written to .tmp and flushed, whatever is where the file
    // and its .bak belong is moved aside as <file>.corrupt-<ts> (never overwritten), and only then is the .tmp put in place.
    // A failure puts back what was moved and throws the 503 of a failed write: nothing changed. Returns the new names.
    private List<string> CommitRecovery(TDoc document)
    {
        var moved = new List<(string From, string To)>();
        try
        {
            CreateDirectory();
            using (var stream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None, WriteBufferSize))
            {
                JsonSerializer.Serialize(stream, document, SerializerOptions);
                stream.Flush(flushToDisk: true);
            }

            foreach (var path in new[] { FilePath, _backupPath })
            {
                if (File.Exists(path))
                {
                    moved.Add((path, MoveAside(path)));
                }
            }

            File.Move(_tempPath, FilePath);
            return moved.Select(m => m.To).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            for (var i = moved.Count - 1; i >= 0; i--)
            {
                try
                {
                    File.Move(moved[i].To, moved[i].From);
                }
                catch (Exception back) when (back is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(back, "Could not move {Moved} back to {Path} after the recovery failed", moved[i].To, moved[i].From);
                }
            }

            throw WriteFailed(ex);
        }
        catch
        {
            TryDelete(_tempPath);
            throw;
        }
    }

    // The plugin's afterRestoreAtLoad step on the restored document; a step that fails leaves it as it was, with an Error.
    private TDoc AfterRestoreAtLoad(TDoc document, StoreSnapshot snapshot)
    {
        if (_afterRestoreAtLoad is null)
        {
            return document;
        }

        try
        {
            var after = _afterRestoreAtLoad(document);
            if (after is not null && after.Version == CurrentVersion)
            {
                return after;
            }

            _logger.LogError(
                "The plugin's step after restoring {File} from {Snapshot} at load returned {What}; the restored data is saved as it is",
                FilePath,
                snapshot.Name,
                after is null ? "no document" : string.Create(CultureInfo.InvariantCulture, $"a document at version {after.Version}"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "The plugin's step after restoring {File} from {Snapshot} at load failed; the restored data is saved as it is", FilePath, snapshot.Name);
        }

        return document;
    }

    // After a restore of a kept snapshot (restored): the data is back, the kept snapshots rotate normally again. Else an
    // incident with no snapshot at all: there is nothing to keep.
    private void ReleaseKeptSnapshots(bool restored = true)
    {
        if (Interlocked.Exchange(ref _kept, null) is null && !File.Exists(KeepSnapshotsMarkerPath))
        {
            return;
        }

        try
        {
            File.Delete(KeepSnapshotsMarkerPath);
            Interlocked.Exchange(ref _keptSnapshotsLogged, 0);
            if (restored)
            {
                _logger.LogInformation("A snapshot of {File} was restored; its earlier snapshots rotate normally again", FilePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete {Marker}; the earlier snapshots stay protected after a restart", KeepSnapshotsMarkerPath);
        }
    }
}
