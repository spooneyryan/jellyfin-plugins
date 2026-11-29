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
    // A pre-operation snapshot whose rotation never deletes the snapshot named spare (the one being restored).
    private async Task<string?> PreOpSnapshotAsync(string directory, string operation, string? spare, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        SnapshotOperations.Require(operation);

        var state = EnsureLoaded();
        if (state.IsReadOnly)
        {
            _logger.LogDebug("Skipped the {Operation} snapshot of {File}: the store is read-only ({Status})", operation, FilePath, state.Status);
            return null;
        }

        WarnUnlessSnapshotDirectory(directory);
        await _snapshotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var utc = _timeProvider.GetUtcNow().UtcDateTime;
            var path = await WriteSnapshotFileAsync(
                SnapshotRotation.PreOpDirectory(directory),
                SnapshotRotation.NewPreOpPath(directory, StoreName, operation, ".json", utc)).ConfigureAwait(false);
            var deleted = SnapshotRotation.RotatePreOp(directory, StoreName, ".json", SnapshotOperations.ToKeep, _logger, spare, nowUtc: utc, keepNames: WarnOfKeptSnapshots(directory)?.Names);
            _logger.LogInformation("Wrote the snapshot {Snapshot} of {File} before {Operation}; rotation deleted {Deleted} older ones", Path.GetFileName(path), FilePath, operation, deleted.Count);
            return path;
        }
        finally
        {
            _snapshotLock.Release();
        }
    }

    // The kept snapshots for a rotation, daily or pre-operation, with one Warning per process (until a restore releases
    // them) while there are any, so kept snapshots never pile up unmentioned.
    private KeptSnapshots<StoreStatus>? WarnOfKeptSnapshots(string directory)
    {
        EnsureLoaded();
        var kept = _kept;
        if (kept is not null && Interlocked.Exchange(ref _keptSnapshotsLogged, 1) == 0)
        {
            _logger.LogWarning(
                "{File} started empty, or was restored from a snapshot or its backup, after its data was missing or unreadable; the earlier snapshots in {Directory}, daily and pre-operation (the {Count} there were on {SinceUtc} UTC), are kept until one of them is restored or {Marker} is deleted",
                FilePath,
                directory,
                kept.Names.Count,
                kept.SinceUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                Path.GetFileName(KeepSnapshotsMarkerPath));
        }

        return kept;
    }

    // At the daily snapshot, just after it was written (so the folder is there and lists): a marker none of whose
    // snapshots is in the folder any more (deleted by hand, or rotated out by an earlier version after a downgrade)
    // keeps nothing, so it is released, with an Information, rather than kept for good with its Warning and its
    // Diagnostics line. A kept snapshot put back after that rotates as any. The SQLite database keeps such a marker
    // instead (SqliteDatabase.KeptForRotation): the two stores differ here.
    private void ReleaseIfNoneIsLeft(string directory)
    {
        EnsureLoaded();
        var kept = _kept;
        if (kept is null || !IsSnapshotDirectory(directory))
        {
            return;
        }

        var there = SnapshotRotation.List(directory, StoreName, ".json").Concat(SnapshotRotation.ListPreOp(directory, StoreName, ".json"));
        if (there.Any(kept.Keeps))
        {
            return;
        }

        lock (_loadLock)
        {
            if (!ReferenceEquals(_kept, kept))
            {
                return;
            }

            _logger.LogInformation(
                "None of the {Count} snapshots of {File} kept since {SinceUtc} UTC is in {Directory} any more; {Marker} is deleted and the snapshots rotate as usual",
                kept.Names.Count,
                FilePath,
                kept.SinceUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                directory,
                Path.GetFileName(KeepSnapshotsMarkerPath));
            ReleaseKeptSnapshots(restored: false);
        }
    }

    // Whether a folder is SnapshotDirectory, the one the kept snapshots' names are of.
    private bool IsSnapshotDirectory(string directory)
        => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
            Path.TrimEndingDirectorySeparator(SnapshotDirectory),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // The restore at load looks only in SnapshotDirectory: say once if a plugin writes its snapshots somewhere else.
    private void WarnUnlessSnapshotDirectory(string directory)
    {
        if (!IsSnapshotDirectory(directory)
            && Interlocked.Exchange(ref _otherSnapshotDirectoryLogged, 1) == 0)
        {
            _logger.LogWarning(
                "Snapshots of {File} are written to {Directory}, but the store restores from {SnapshotDirectory} when its file is missing; give the store the folder its snapshots go to",
                FilePath,
                directory,
                SnapshotDirectory);
        }
    }

    // Writes the current document to path through a .tmp file; directory is created first.
    private async Task<string> WriteSnapshotFileAsync(string directory, string path)
    {
        Directory.CreateDirectory(directory);
        var temp = path + ".tmp";
        try
        {
            var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, WriteBufferSize, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(stream, EnsureLoaded().Document, SerializerOptions, CancellationToken.None).ConfigureAwait(false);
#pragma warning disable CA1849 // FlushAsync can't force the write through to disk.
                stream.Flush(flushToDisk: true);
#pragma warning restore CA1849
            }

            File.Move(temp, path);
            return path;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    // Runs under _loadLock, once a load succeeded: reads the .keep-snapshots marker, and writes it when the store started
    // empty now, was restored from a snapshot, or from a .bak older than a snapshot holding other data (KeepEverySnapshot).
    // moved: this load (or an attempt of it that failed) moved a file aside. A new incident records the snapshots there are
    // then, the earlier kept ones among them; a store still empty after a restart with nothing moved keeps the first record.
    private void UpdateKeepSnapshotsMarker(LoadedState state, bool moved)
    {
        var existing = ReadKeepSnapshotsMarker();
        var incident = state.Status == StoreStatus.RestoredFromSnapshot
            || (state.Status == StoreStatus.RecoveredEmpty && (existing is null || moved))
            || state.KeepsSnapshots;
        if (!incident)
        {
            _kept = existing;
            return;
        }

        KeepEverySnapshot(_timeProvider.GetUtcNow().UtcDateTime, state.Message, state.Status, existing);
    }

    // Runs under _loadLock: every snapshot there is now, daily and pre-operation, is kept from now on, by name (a
    // snapshot taken after this, while the clock is behind, is dated before any time that covers the ones there are, so
    // a time can't tell them apart). The marker also holds the later of now and the newest snapshot's time plus a
    // second, never moved back, which earlier plugin versions read as "every snapshot dated before it". With no snapshot at all
    // there is nothing to keep, and no marker. Returns that time, or null.
    private DateTime? KeepEverySnapshot(DateTime now, string? reason, StoreStatus incident, KeptSnapshots<StoreStatus>? existing)
    {
        var snapshots = SnapshotRotation.List(SnapshotDirectory, StoreName, ".json").Concat(SnapshotRotation.ListPreOp(SnapshotDirectory, StoreName, ".json")).ToList();
        var kept = KeepSnapshotsMarker.Record(snapshots, now, incident, existing);
        if (kept is null)
        {
            ReleaseKeptSnapshots(restored: false);
            return null;
        }

        _kept = kept;
        Interlocked.Exchange(ref _keptSnapshotsLogged, 0);
        if (KeepSnapshotsMarker.Write(KeepSnapshotsMarkerPath, kept, reason, SerializerOptions, _logger, FilePath))
        {
            _logger.LogInformation("Recorded in {Marker} that the {Count} snapshots of {File} there are now are to be kept", KeepSnapshotsMarkerPath, kept.Names.Count, FilePath);
        }

        return kept.BeforeUtc;
    }

    // The marker's kept snapshots, or null when there is none (KeepSnapshotsMarker.Read, shared with the SQLite
    // database): the names; the older shapes {KeepSnapshotsBeforeUtc, Reason} and {KeepSnapshotsBeforeUtc,
    // SinceUtc, Reason} recorded by name once, only one of them dated before the incident releasing them; a marker that
    // can't be read left as it is and still protecting, by its own time, in this process.
    private KeptSnapshots<StoreStatus>? ReadKeepSnapshotsMarker()
        => KeepSnapshotsMarker.Read<StoreStatus>(KeepSnapshotsMarkerPath, FilePath, NamesDatedBefore, SerializerOptions, _logger, _timeProvider);

    // The names of the snapshots there are, daily and pre-operation, dated before a time.
    private HashSet<string> NamesDatedBefore(DateTime utc)
        => SnapshotRotation.NamesBefore(SnapshotDirectory, StoreName, ".json", utc);

    // Records the snapshot just restored (by an admin, or at load), so a later restore at load tries the snapshots taken
    // since then first, then this one, before the rest (RecoveryCandidates).
    private void RememberRestore(StoreSnapshot snapshot)
    {
        try
        {
            var marker = new JsonObject
            {
                ["Snapshot"] = snapshot.Name,
                ["RestoredUtc"] = _timeProvider.GetUtcNow().UtcDateTime
            };
            File.WriteAllText(LastRestoreMarkerPath, marker.ToJsonString(SerializerOptions));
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
            if (File.Exists(LastRestoreMarkerPath)
                && JsonNode.Parse(File.ReadAllBytes(LastRestoreMarkerPath)) is JsonObject marker
                && marker["Snapshot"] is JsonValue name
                && name.TryGetValue<string>(out var snapshot)
                && !string.IsNullOrWhiteSpace(snapshot)
                && marker["RestoredUtc"] is JsonValue value
                && value.TryGetValue<DateTime>(out var utc))
            {
                return (snapshot, utc.Kind == DateTimeKind.Utc ? utc : utc.ToUniversalTime());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not read {Marker}; the snapshots are tried newest first", LastRestoreMarkerPath);
        }

        return null;
    }
}
