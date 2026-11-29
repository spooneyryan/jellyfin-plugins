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
    private LoadedState EnsureLoaded()
    {
        var state = _state;
        if (state is not null)
        {
            return state;
        }

        lock (_loadLock)
        {
            return _state ??= Load();
        }
    }

    private TDoc CreateEmpty()
    {
        var empty = _createEmpty() ?? throw new InvalidOperationException("The store's empty-document factory returned null.");
        if (empty.Version != CurrentVersion)
        {
            throw new InvalidOperationException(
                $"The store's empty document is at version {empty.Version}; this store writes version {CurrentVersion}.");
        }

        return empty;
    }

    private string Timestamp() => _timeProvider.GetUtcNow().UtcDateTime.ToString(FileTimestampFormat, CultureInfo.InvariantCulture);

    // Runs under _loadLock.
    private LoadedState Load()
    {
        LoadedState state;
        try
        {
            state = LoadFromDisk();
            UpdateKeepSnapshotsMarker(state, moved: _movedFile is not null || _movedBackup is not null);
        }
        catch (SnapshotUnavailableException ex)
        {
            // The file is missing (or was empty) and the snapshot to restore is in use just now: nothing is restored,
            // and the next use tries again. As below, only the first failure is an Error, naming the snapshot, not the
            // missing file; the 503 names the snapshot's file only.
            if (_readFailureLogged)
            {
                _logger.LogDebug(ex.Inner, "Still could not read the snapshot {Snapshot} of {File}", ex.Snapshot.Path, FilePath);
            }
            else
            {
                _readFailureLogged = true;
                _logger.LogError(
                    ex.Inner,
                    "{File}: {Reason}, and its snapshot {Snapshot} couldn't be read just now; nothing was restored, and the data is unavailable until it can be read (the next use tries again)",
                    FilePath,
                    ex.Reason,
                    ex.Snapshot.Path);
            }

            throw new PluginException(PluginErrorKind.Unavailable, StoreMessages.SnapshotReadFailed(ex.Snapshot.Name), ex.Inner);
        }
        catch (LoadStepFailedException ex)
        {
            // A step of putting the data back failed: moving what couldn't be read aside, or writing the copy kept
            // before an upgrade. What this attempt had moved is back in place (LoadFromDisk), and the next use tries
            // again; logged as above, worded for what failed.
            if (_readFailureLogged)
            {
                _logger.LogDebug(ex.InnerException, "Still could not load {File}: {What}", FilePath, ex.What);
            }
            else
            {
                _readFailureLogged = true;
                _logger.LogError(ex.InnerException, "{File}: {What}; the data is unavailable until that works (the next use tries again)", FilePath, ex.What);
            }

            throw new PluginException(PluginErrorKind.Unavailable, ex.Message, ex.InnerException);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not corruption: nothing is moved or replaced, and the next use tries again. Any signed-in user's request
            // can cause that retry, so only the first failure is an Error; the rest are Debug until a load succeeds.
            if (_readFailureLogged)
            {
                _logger.LogDebug(ex, "Still could not read {File}", FilePath);
            }
            else
            {
                _readFailureLogged = true;
                _logger.LogError(ex, "Could not read {File}; the data is unavailable until it can be read", FilePath);
            }

            throw new PluginException(PluginErrorKind.Unavailable, StoreMessages.ReadFailed, ex);
        }

        _movedFile = null;
        _movedBackup = null;
        if (_readFailureLogged)
        {
            _readFailureLogged = false;
            _logger.LogInformation("{File} could be read again", FilePath);
        }

        return state;
    }

    // Runs under _loadLock: the file, else its .bak, else the snapshots (the class's remarks; the kit's README has the table of
    // every case).
    private LoadedState LoadFromDisk()
    {
        var file = Slot.Missing;
        if (File.Exists(FilePath))
        {
            var bytes = File.ReadAllBytes(FilePath);
            if (IsBlank(bytes))
            {
                // No data: moved aside all the same (so a restore never turns it into the .bak), then as good as missing.
                file = _movedFile = new Slot(Found.Blank, MoveAsideOrFail(isBackup: false));
                _logger.LogWarning("{File} was empty; moved it to {CorruptFile}", FilePath, file.MovedTo);
            }
            else
            {
                var parsed = Parse(bytes);
                if (parsed.Error is null)
                {
                    return Use(FilePath, bytes, parsed, recovery: null);
                }

                // Left in place until something takes its place (below).
                file = new Slot(Found.Unreadable, Error: parsed.Error);
            }
        }
        else if (_movedFile is { } earlier)
        {
            // An earlier attempt of this load moved it aside and then failed: say what it was.
            file = earlier;
        }

        var backup = Slot.Missing;
        if (File.Exists(_backupPath))
        {
            var bytes = File.ReadAllBytes(_backupPath);
            if (IsBlank(bytes))
            {
                backup = _movedBackup = new Slot(Found.Blank, MoveAsideOrFail(isBackup: true));
                _logger.LogWarning("The backup {Backup} of {File} was empty; moved it to {CorruptFile}", _backupPath, FilePath, backup.MovedTo);
            }
            else
            {
                var parsed = Parse(bytes);
                if (parsed.Error is null)
                {
                    // The .bak takes the file's place: an unreadable file goes aside first, so a save never makes it the .bak.
                    var fileInPlace = file.InPlace;
                    var backupUtc = LastWriteUtc(_backupPath);
                    file = MoveAsideIfUnreadable(file, isBackup: false);
                    if (file.Kind == Found.Missing)
                    {
                        _logger.LogWarning("{File} is missing; using its backup {Backup}", FilePath, _backupPath);
                    }

                    LoadedState used;
                    try
                    {
                        used = Use(_backupPath, bytes, parsed, FileReason(file));
                    }
                    catch (LoadStepFailedException) when (fileInPlace)
                    {
                        // The .bak's copy from before its upgrade couldn't be written: the file goes back, so that the
                        // next attempt, or a restart, finds what this one found.
                        PutBack(file, isBackup: false);
                        throw;
                    }

                    LogMovedAside(file, fileInPlace, isBackup: false);
                    return used.Status == StoreStatus.RecoveredFromBackup ? NoteNewerSnapshot(used, backupUtc) : used;
                }

                backup = new Slot(Found.Unreadable, Error: parsed.Error);
            }
        }
        else if (_movedBackup is { } earlier)
        {
            backup = earlier;
        }

        // A fresh install, or the data is gone or unreadable: with snapshots of it there, never start empty beside them, or
        // the daily rotation would delete the last copies of the data within SnapshotsToKeep days.
        var reason = FileReason(file) + BackupReason(backup, file);
        var choice = ChooseSnapshot(reason);
        if (choice.Snapshot is not null)
        {
            // What couldn't be read goes aside first (never overwritten, never deleted): the restored data is saved as
            // the file, and a later save would otherwise make the file the .bak, or overwrite the .bak. When the .bak
            // can't be moved, the file goes back, as an admin's recovery does: otherwise the next start would find only
            // the .bak, and never name the file moved aside.
            var fileInPlace = file.InPlace;
            var backupInPlace = backup.InPlace;
            file = MoveAsideIfUnreadable(file, isBackup: false);
            try
            {
                backup = MoveAsideIfUnreadable(backup, isBackup: true);
            }
            catch (LoadStepFailedException) when (fileInPlace)
            {
                PutBack(file, isBackup: false);
                throw;
            }

            LogMovedAside(file, fileInPlace, isBackup: false);
            LogMovedAside(backup, backupInPlace, isBackup: true);
            return RestoredAtLoad(choice, FileReason(file) + BackupReason(backup, file));
        }

        if (file.Kind == Found.Unreadable || backup.Kind == Found.Unreadable)
        {
            return DataUnreadable(reason, file, backup, choice);
        }

        if (choice.Unusable.Count > 0)
        {
            return DataMissing(reason, choice);
        }

        if (file.Kind == Found.Missing && backup.Kind == Found.Missing)
        {
            _logger.LogDebug("{File} doesn't exist yet, and none of its {Count} snapshots holds data; starting empty", FilePath, choice.Count);
            return new LoadedState(CreateEmpty(), StoreStatus.Ok, null, null, null);
        }

        // Only files that held no data, moved aside: nothing is lost, so the data starts empty, and the banner says so.
        _logger.LogError("{File}: {Reason}; no snapshot holds data, so it starts with an empty document", FilePath, reason);
        return new LoadedState(CreateEmpty(), StoreStatus.RecoveredEmpty, null, null, reason + ", so the data starts empty.");
    }

    // The banner's first words on the file: "The data file was missing" or what was found and where it went.
    private static string FileReason(Slot file) => file.Kind switch
    {
        Found.Blank => "The data file was empty and was moved to " + Path.GetFileName(file.MovedTo),
        Found.Unreadable when file.MovedTo is not null => "The data file couldn't be read and was moved to " + Path.GetFileName(file.MovedTo),
        Found.Unreadable => "The data file couldn't be read",
        _ => "The data file was missing"
    };

    // What follows on the .bak, when it gave nothing: none, or what was found and where it went.
    private static string BackupReason(Slot backup, Slot file) => backup.Kind switch
    {
        Found.Blank => ", and its backup was empty and was moved to " + Path.GetFileName(backup.MovedTo),
        Found.Unreadable when backup.MovedTo is not null => ", and its backup couldn't be read and was moved to " + Path.GetFileName(backup.MovedTo),
        Found.Unreadable => file.Kind == Found.Unreadable ? ", and its backup couldn't be read either" : ", and its backup couldn't be read",
        _ => " and there was no backup"
    };

    // No bytes, or only white space (after a byte order mark): no data at all, as good as a missing file.
    private static bool IsBlank(byte[] bytes)
    {
        foreach (var b in JsonStoreFormat.SkipByteOrderMark(bytes))
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
        }

        return true;
    }

    // Moves the file or its .bak aside as <file>.corrupt-<ts>, a name no file has (UniquePath): never overwritten, never
    // deleted, and listed with the kept files.
    private string MoveAside(string path)
    {
        var target = UniquePath(FilePath + ".corrupt-" + Timestamp());
        File.Move(path, target);
        return target;
    }

    // MoveAside for a load: the file or its .bak, a failure as the 503 of a step that failed (LoadStepFailedException),
    // so that it isn't taken for a file that can't be read.
    private string MoveAsideOrFail(bool isBackup)
    {
        try
        {
            return MoveAside(isBackup ? _backupPath : FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LoadStepFailedException(
                isBackup ? "its backup " + _backupPath + " couldn't be moved aside to put the data back in its place" : "it couldn't be moved aside to put its backup or a snapshot in its place",
                StoreMessages.MoveAsideFailed,
                ex);
        }
    }

    // An unreadable file or .bak still in place goes aside, remembered in case this attempt fails; anything else stays.
    // Logged by LogMovedAside once the step it is part of has worked: one that fails puts it back (PutBack).
    private Slot MoveAsideIfUnreadable(Slot slot, bool isBackup)
    {
        if (!slot.InPlace)
        {
            return slot;
        }

        var moved = slot with { MovedTo = MoveAsideOrFail(isBackup) };
        if (isBackup)
        {
            _movedBackup = moved;
        }
        else
        {
            _movedFile = moved;
        }

        return moved;
    }

    // The Error of an unreadable file or .bak this attempt moved aside (MoveAsideIfUnreadable), now that it stays there.
    private void LogMovedAside(Slot slot, bool movedNow, bool isBackup)
    {
        if (!movedNow || slot.MovedTo is null)
        {
            return;
        }

        if (isBackup)
        {
            _logger.LogError(slot.Error, "Could not read the backup {Backup} of {File}; moved it to {CorruptFile}", _backupPath, FilePath, slot.MovedTo);
        }
        else
        {
            _logger.LogError(slot.Error, "Could not read {File}; moved it to {CorruptFile}", FilePath, slot.MovedTo);
        }
    }

    // Puts back what this attempt of a load moved aside when a later step of it failed, so the next attempt, or a restart,
    // finds what this one found (the way an admin's recovery puts back what it moved). If that fails too, the slot stays
    // remembered (_movedFile, _movedBackup), so the next attempt still names it, and an Error says where it is.
    private void PutBack(Slot slot, bool isBackup)
    {
        var path = isBackup ? _backupPath : FilePath;
        if (slot.MovedTo is not { } movedTo)
        {
            return;
        }

        try
        {
            File.Move(movedTo, path);
            if (isBackup)
            {
                _movedBackup = null;
            }
            else
            {
                _movedFile = null;
            }

            _logger.LogDebug("Moved {Moved} back to {Path}: the rest of the load failed", movedTo, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not move {Moved} back to {Path} after the load failed; it stays where it is, and the banner names it", movedTo, path);
        }
    }

    private DateTime? LastWriteUtc(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not read the time of {Path}", path);
            return null;
        }
    }

    // RecoveredFromBackup: the .bak is the data before the last write, or older (a write that couldn't refresh it, as
    // ReplaceFile's fallback says). When the newest snapshot that holds data (RecoveryCandidates' order) was taken
    // after the .bak was written and holds other data, it may hold changes the .bak lacks: the banner names it, and the
    // snapshots there are now are kept (the marker), or they would rotate out within SnapshotsToKeep days. Reads only;
    // a snapshot that can't be read is passed over.
    private LoadedState NoteNewerSnapshot(LoadedState state, DateTime? backupUtc)
    {
        if (backupUtc is null)
        {
            return state;
        }

        var backupSecond = new DateTime(backupUtc.Value.Ticks - (backupUtc.Value.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
        JsonNode? empty = null;
        foreach (var candidate in RecoveryCandidates(_timeProvider.GetUtcNow().UtcDateTime, out _))
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(candidate.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not read the snapshot {Snapshot} to compare it with the backup of {File}", candidate.Path, FilePath);
                continue;
            }

            if (IsBlank(bytes))
            {
                continue;
            }

            JsonNode? node;
            try
            {
                var utf8 = JsonStoreFormat.SkipByteOrderMark(bytes);
                var version = JsonStoreFormat.ReadVersion(utf8) ?? 1;
                if (version > CurrentVersion)
                {
                    continue;
                }

                node = JsonSerializer.SerializeToNode(Upgrade(ParseObject(utf8), version, PluginErrorKind.Conflict, "The snapshot " + candidate.Name), SerializerOptions);
            }
            catch (Exception ex) when (ex is JsonException or PluginException)
            {
                continue;
            }

            empty ??= JsonSerializer.SerializeToNode(CreateEmpty(), SerializerOptions);
            if (JsonNode.DeepEquals(node, empty))
            {
                continue;
            }

            // The newest snapshot that holds data.
            if (candidate.Utc < backupSecond || JsonNode.DeepEquals(node, JsonSerializer.SerializeToNode(state.Document, SerializerOptions)))
            {
                return state;
            }

            _logger.LogWarning(
                "{File} was restored from its backup, written {BackupUtc} UTC, but its snapshot {Snapshot} taken {SnapshotUtc} UTC holds other data, maybe changes the backup lacks; every snapshot is kept until one of them is restored or {Marker} is deleted",
                FilePath,
                backupUtc.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                candidate.Name,
                candidate.Utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                Path.GetFileName(KeepSnapshotsMarkerPath));
            return state.WithNote(
                string.Create(CultureInfo.InvariantCulture, $" A newer snapshot from {candidate.Utc:yyyy-MM-dd HH:mm} UTC exists ({candidate.Name}); restore it on the plugin's settings page if it holds changes the backup lacks. The snapshots, daily and pre-operation, are kept until you restore one of them (or delete {Path.GetFileName(KeepSnapshotsMarkerPath)})."),
                keepsSnapshots: true);
        }

        return state;
    }

    // Reads the version and, at the current version, the document: Error is set when the file isn't one JSON object with a
    // valid Version, or doesn't deserialize at the current version. An older or newer file is only versioned here.
    private Parsed Parse(byte[] bytes)
    {
        try
        {
            var declared = JsonStoreFormat.ReadVersion(JsonStoreFormat.SkipByteOrderMark(bytes));
            var version = declared ?? 1;
            return version == CurrentVersion ? new Parsed(version, DeserializeCurrent(bytes, versionMissing: declared is null), null) : new Parsed(version, null, null);
        }
        catch (JsonException ex)
        {
            return new Parsed(0, null, ex);
        }
    }

    // The data at its version: read as it is, upgraded and saved, or a newer version's served read-only. recovery is null for
    // the file itself, else why its .bak is used instead.
    private LoadedState Use(string path, byte[] bytes, Parsed parsed, string? recovery)
    {
        if (parsed.Version > CurrentVersion)
        {
            return LoadNewer(path, bytes, parsed.Version);
        }

        if (parsed.Version < CurrentVersion)
        {
            return Migrate(path, bytes, parsed.Version, recovery);
        }

        if (recovery is null)
        {
            _logger.LogInformation("Loaded {File} (schema version {Version})", path, parsed.Version);
            return new LoadedState(parsed.Document!, StoreStatus.Ok, parsed.Version, null, null);
        }

        _logger.LogWarning("Restored {File} from its backup {Backup}; the most recent change may be missing", FilePath, path);
        return new LoadedState(
            parsed.Document!,
            StoreStatus.RecoveredFromBackup,
            parsed.Version,
            null,
            recovery + "; the backup copy was used, so the most recent change may be missing.");
    }

    private TDoc DeserializeCurrent(byte[] bytes, bool versionMissing)
    {
        var utf8 = JsonStoreFormat.SkipByteOrderMark(bytes);
        if (!versionMissing)
        {
            return JsonSerializer.Deserialize<TDoc>(utf8, SerializerOptions)
                ?? throw new JsonException("The file holds no document.");
        }

        // A file without a Version is version 1, which is current here: give the document its version explicitly.
        var root = ParseObject(utf8);
        root[JsonStoreFormat.VersionProperty] = CurrentVersion;
        return root.Deserialize<TDoc>(SerializerOptions) ?? throw new JsonException("The file holds no document.");
    }

    private LoadedState LoadNewer(string path, byte[] bytes, int version)
    {
        // Show what this version can read, but never write: the file stays exactly as the newer version left it.
        TDoc document;
        try
        {
            document = JsonSerializer.Deserialize<TDoc>(JsonStoreFormat.SkipByteOrderMark(bytes), SerializerOptions) ?? CreateEmpty();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning(ex, "{File} can't be shown by this version either; serving no data", path);
            document = CreateEmpty();
        }

        _logger.LogError(
            "{File} was written by a newer plugin version (schema {Version}; this version reads up to {CurrentVersion}). The data is read-only until that version is installed again or an export is restored",
            path,
            version,
            CurrentVersion);
        return new LoadedState(
            document,
            StoreStatus.ReadOnlyNewerVersion,
            version,
            null,
            string.Create(
                CultureInfo.InvariantCulture,
                $"The data was written by a newer plugin version (schema {version}; this version reads up to {CurrentVersion}), so it is read-only. Install that version or restore an export."),
            newerFile: bytes);
    }

    private LoadedState Migrate(string path, byte[] bytes, int fromVersion, string? recovery)
    {
        string copyPath;
        try
        {
            copyPath = KeepPreUpgradeCopy(path, bytes, fromVersion);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing is upgraded without its copy; not a file that can't be read.
            throw new LoadStepFailedException(
                string.Create(CultureInfo.InvariantCulture, $"the copy of {path} kept before its upgrade from schema {fromVersion} couldn't be written"),
                StoreMessages.UpgradeCopyFailed,
                ex);
        }

        var step = fromVersion;
        TDoc document;
        try
        {
            var root = ParseObject(JsonStoreFormat.SkipByteOrderMark(bytes));
            for (; step < CurrentVersion; step++)
            {
                _migrations[step].Apply(root);
                root[JsonStoreFormat.VersionProperty] = step + 1;
            }

            document = root.Deserialize<TDoc>(SerializerOptions) ?? throw new JsonException("The upgraded file holds no document.");
            if (document.Version != CurrentVersion)
            {
                throw new JsonException(
                    string.Create(CultureInfo.InvariantCulture, $"The upgraded document reads as version {document.Version}."));
            }
        }
        catch (Exception ex)
        {
            // Never the corrupt-file path: the file stays as it is, and so does .bak.
            var failedStep = step < CurrentVersion
                ? string.Create(CultureInfo.InvariantCulture, $"the migration from version {step} to {step + 1}")
                : "reading the upgraded data";
            _logger.LogError(
                ex,
                "Could not upgrade {File} from schema {FromVersion} to {ToVersion}: {FailedStep} failed. Nothing was changed; the data is read-only until the previous plugin version is installed or an export is restored",
                path,
                fromVersion,
                CurrentVersion,
                failedStep);
            return new LoadedState(
                CreateEmpty(),
                StoreStatus.ReadOnlyMigrationFailed,
                fromVersion,
                null,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The data couldn't be upgraded from schema {fromVersion} to {CurrentVersion} ({failedStep} failed); nothing was changed. Install the previous plugin version or restore an export."));
        }

        try
        {
            // Persist at once. If that fails, the upgraded data is still served and the next write saves it.
            Commit(document);
            _logger.LogInformation(
                "Upgraded {File} from schema {FromVersion} to {ToVersion}; the previous file was copied to {Copy}",
                FilePath,
                fromVersion,
                CurrentVersion,
                copyPath);
        }
        catch (PluginException)
        {
            // Commit logged the failure.
        }

        var upgraded = string.Create(
            CultureInfo.InvariantCulture,
            $"The data was upgraded from schema {fromVersion} to {CurrentVersion}; the previous file was kept as {Path.GetFileName(copyPath)}.");
        return recovery is null
            ? new LoadedState(document, StoreStatus.Migrated, fromVersion, fromVersion, upgraded)
            : new LoadedState(
                document,
                StoreStatus.RecoveredFromBackup,
                fromVersion,
                fromVersion,
                recovery + "; the backup copy was used, so the most recent change may be missing. " + upgraded);
    }

    // Keeps the file as it was before touching anything, as .v<N>-<ts>: the bytes the upgrade read, the original's
    // exactly. They are written to <copy>.tmp and flushed to disk before the copy gets its name, so a kill or a power
    // cut never leaves a partial file under a name ListKeptFiles lists and the downgrade procedure restores; a .tmp a
    // killed copy left is never reused and is deleted here. While an upgrade keeps failing, every start loads the same
    // file again: an identical earlier copy is reused rather than adding one more full copy per restart (the copies
    // stay until an admin deletes them).
    private string KeepPreUpgradeCopy(string path, byte[] bytes, int fromVersion)
    {
        var filePrefix = Path.GetFileName(FilePath) + ".";
        var prefix = string.Create(CultureInfo.InvariantCulture, $"{filePrefix}v{fromVersion}-");
        var directory = Path.GetDirectoryName(FilePath)!;
        string? reusable = null;
        var leftovers = new List<string>();
        foreach (var candidate in Directory.EnumerateFiles(directory, prefix + "*"))
        {
            var name = Path.GetFileName(candidate);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = name.AsSpan(filePrefix.Length);
            if (rest.EndsWith(CopyTempSuffix, StringComparison.OrdinalIgnoreCase)
                && TryParseKeptName(rest[..^CopyTempSuffix.Length], out _, out _, out _))
            {
                leftovers.Add(candidate);
            }
            else if (reusable is null && TryParseKeptName(rest, out _, out _, out _) && HasContent(candidate, bytes))
            {
                reusable = candidate;
            }
        }

        foreach (var leftover in leftovers)
        {
            _logger.LogInformation("Deleting {Copy}, a copy of {File} that an earlier upgrade attempt didn't finish", leftover, path);
            TryDelete(leftover);
        }

        if (reusable is not null)
        {
            _logger.LogInformation("Reusing {Copy}, an identical copy of {File} from an earlier upgrade attempt", reusable, path);
            return reusable;
        }

        var copyPath = UniquePath(string.Create(CultureInfo.InvariantCulture, $"{FilePath}.v{fromVersion}-{Timestamp()}"));
        var copyTempPath = copyPath + CopyTempSuffix;
        try
        {
            using (var stream = new FileStream(copyTempPath, FileMode.Create, FileAccess.Write, FileShare.None, WriteBufferSize))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(copyTempPath, copyPath);
        }
        catch
        {
            TryDelete(copyTempPath);
            throw;
        }

        return copyPath;
    }

    private bool HasContent(string file, byte[] bytes)
    {
        try
        {
            return new FileInfo(file).Length == bytes.LongLength && File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable old copy doesn't stop the upgrade; a new copy is made instead.
            _logger.LogDebug(ex, "Could not compare {Copy}", file);
            return false;
        }
    }
}
