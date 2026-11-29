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

/// <summary>
/// A plugin's data in one JSON file, the kit's default storage engine. The whole document lives in memory as an
/// immutable snapshot, so reads never block.
/// </summary>
/// <remarks>
/// <para><b>Load</b> (lazily, on first use). A file that reads is the data, even with no records. A missing file falls
/// back to <c>.bak</c>. A file with no bytes or white space only holds no data: it is moved aside as
/// <c>.corrupt-&lt;ts&gt;</c> and counts as missing, and so does an empty <c>.bak</c>. A file that isn't one valid JSON
/// object, or doesn't deserialize at the current schema version, is unreadable: a readable <c>.bak</c> takes its place,
/// the file moved aside as <c>.corrupt-&lt;ts&gt;</c> first; the <c>.bak</c> goes through the same version handling.
/// With no usable <c>.bak</c> (none, an empty one, or an unreadable one, which is moved aside the same way when
/// something takes its place), the store looks in <see cref="SnapshotDirectory"/>: the newest snapshot that reads and
/// holds data is restored (<see cref="StoreStatus.RestoredFromSnapshot"/>, as the SQLite database does). When none can
/// be, the store never starts empty on its own where data may be lost (the SQLite database's rule): an unreadable file
/// or <c>.bak</c> is left in place and the store is read-only (<see cref="StoreStatus.ReadOnlyDataUnreadable"/>), and
/// so it is when snapshots that may hold data exist but none can be used
/// (<see cref="StoreStatus.ReadOnlyDataMissing"/>), until an admin restores a snapshot or starts empty
/// (<see cref="RecoverAsync(string, bool, CancellationToken)"/>). It starts empty only when nothing held data: no file (a fresh install,
/// <see cref="StoreStatus.Ok"/>) or empty ones moved aside (<see cref="StoreStatus.RecoveredEmpty"/>), and no snapshot
/// that holds data. A load that moved an empty file aside and then failed (a 503, below) remembers it for the next
/// attempt; one that moved an unreadable file aside and then failed to put the data in its place moves it back. A file
/// of a newer schema version makes the store read-only (<see cref="StoreStatus.ReadOnlyNewerVersion"/>). A file of an
/// older version is copied to <c>.v&lt;N&gt;-&lt;ts&gt;</c> (or an identical earlier copy is reused), upgraded by the
/// <see cref="IJsonMigration"/> steps and saved at once. A failed upgrade never counts as corruption: the file stays
/// byte-identical, nothing is quarantined, <c>.bak</c> isn't tried, and the store serves an empty document read-only
/// (<see cref="StoreStatus.ReadOnlyMigrationFailed"/>). A file that can't be read at all (locked, no access) makes
/// every use throw a 503 <see cref="PluginException"/> until it can be; nothing is moved or replaced then, and only the
/// first failure is logged as an Error.</para>
/// <para><b>Write</b> (<see cref="UpdateAsync"/>). One writer at a time: the new document is serialized to <c>.tmp</c>,
/// flushed to disk, and swapped in with <see cref="File.Replace(string, string, string?)"/>, which keeps the previous file
/// as <c>.bak</c>; where that fails (a read-only or open <c>.bak</c>), a plain overwrite replaces the file and a Warning
/// says that <c>.bak</c> is no longer refreshed. Only then is the new snapshot published. A failed write removes
/// <c>.tmp</c>, leaves memory and file unchanged, and throws a 503 <see cref="PluginException"/>.</para>
/// <para>Time stamps in file names are UTC. Plugins create their store with a logger from
/// <c>KitOptions.CreateLogger(factory, "Storage")</c>, and every plugin's tests run the kit's
/// <c>StoreConformanceTests</c> against it.</para>
/// </remarks>
/// <typeparam name="TDoc">The document type.</typeparam>
internal sealed partial class JsonDocumentStore<TDoc> : IDisposable
    where TDoc : class, IVersionedDocument
{
    /// <summary>The suffix of <see cref="KeepSnapshotsMarkerPath"/>.</summary>
    public const string KeepSnapshotsMarkerSuffix = KeepSnapshotsMarker.Suffix;

    /// <summary>The suffix of <see cref="LastRestoreMarkerPath"/>.</summary>
    public const string LastRestoreMarkerSuffix = ".last-restore";

    private const string FileTimestampFormat = "yyyyMMddHHmmss";
    private const int WriteBufferSize = 64 * 1024;

    // A pre-upgrade copy is written as <copy>.tmp and renamed once on disk (KeepPreUpgradeCopy); never listed as kept.
    private const string CopyTempSuffix = ".tmp";

    // How much of a snapshot is read to find its Version when listing (a store writes it first).
    private const int VersionPeekBytes = 64 * 1024;

    private readonly string _backupPath;
    private readonly string _tempPath;
    private readonly Func<TDoc> _createEmpty;
    private readonly Func<TDoc, TDoc>? _afterRestoreAtLoad;
    private readonly bool _recoveryPage;
    private readonly Dictionary<int, IJsonMigration> _migrations;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _snapshotLock = new(1, 1);
    private readonly Lock _loadLock = new();

    // Completed when an admin's recovery makes a read-only store writable (WaitUntilWritableAsync).
    private readonly TaskCompletionSource _writable = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile LoadedState? _state;
    private long _lastSnapshotTicks;

    // The .keep-snapshots marker: the snapshots there were when the data was last found missing or unreadable (the store
    // started empty, or was restored from a snapshot or its backup), never rotated out, across restarts, until one of them
    // is restored. Null when there is none.
    private volatile KeptSnapshots<StoreStatus>? _kept;

    // 1 once the kept snapshots have been mentioned in a Warning in this process.
    private int _keptSnapshotsLogged;

    // 1 once a snapshot outside SnapshotDirectory has been mentioned in a Warning.
    private int _otherSnapshotDirectoryLogged;

    // What an attempt to load moved aside, the file or its .bak, when it then failed (a 503: the .bak or a snapshot
    // couldn't be read just then): the next attempt finds the file missing, and still says what it was. Cleared once a
    // load succeeds; guarded by _loadLock.
    private Slot? _movedFile;
    private Slot? _movedBackup;

    // Whether a failure to read the file has been logged as an Error since the last successful load; guarded by _loadLock.
    private bool _readFailureLogged;

    // 1 once the fallback from File.Replace to a plain overwrite has been logged as a Warning.
    private int _replaceFallbackLogged;

    /// <summary>
    /// Initializes a new instance of the <see cref="JsonDocumentStore{TDoc}"/> class. Nothing is read until the store is
    /// first used.
    /// </summary>
    /// <param name="file">The store file, for example <c>&lt;data&gt;/bookmarks/bookmarks.json</c>. Created on first write.</param>
    /// <param name="currentVersion">The schema version this build writes; 1 or more.</param>
    /// <param name="createEmpty">Creates the empty document, at <paramref name="currentVersion"/>.</param>
    /// <param name="migrations">One step from each version below <paramref name="currentVersion"/>.</param>
    /// <param name="logger">The logger (category <c>Jellyfin.Plugin.&lt;X&gt;.Kit.Storage</c>).</param>
    /// <param name="serializerOptions">The serializer options; <see cref="JsonStoreFormat.Options"/> by default.</param>
    /// <param name="timeProvider">The clock for file time stamps; the system clock by default.</param>
    /// <param name="snapshotDirectory">The snapshot folder the store restores from when its file is missing, empty or
    /// unreadable (<see cref="SnapshotDirectory"/>); <c>snapshots</c> next to the file by default.</param>
    /// <param name="afterRestoreAtLoad">The plugin's step for data restored from a snapshot at load
    /// (<see cref="StoreStatus.RestoredFromSnapshot"/>), the one its admin <i>Restore snapshot</i> runs after
    /// <see cref="RestoreSnapshotAsync(string, CancellationToken)"/>, such as Bookmarks ending the clip jobs the snapshot held queued or being made. It
    /// gets the restored document at <paramref name="currentVersion"/>, runs under the load lock before the document is
    /// saved, and returns the document to save (the same instance for no change); it must not use the store. If it throws,
    /// or returns no document or one at another version, an Error says so and the restored document is saved as it is.
    /// None by default.</param>
    /// <param name="recoveryPage">Whether the plugin's settings page offers an admin the recovery
    /// (<see cref="RecoverAsync(string, bool, CancellationToken)"/>) while the data is missing or unreadable: the banner and the Error say how to go on
    /// accordingly (false for <c>kit-users.json</c> of a plugin without such a page). True by default.</param>
    public JsonDocumentStore(
        string file,
        int currentVersion,
        Func<TDoc> createEmpty,
        IReadOnlyList<IJsonMigration> migrations,
        ILogger logger,
        JsonSerializerOptions? serializerOptions = null,
        TimeProvider? timeProvider = null,
        string? snapshotDirectory = null,
        Func<TDoc, TDoc>? afterRestoreAtLoad = null,
        bool recoveryPage = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(file);
        ArgumentOutOfRangeException.ThrowIfLessThan(currentVersion, 1);
        ArgumentNullException.ThrowIfNull(createEmpty);
        ArgumentNullException.ThrowIfNull(migrations);
        ArgumentNullException.ThrowIfNull(logger);

        _migrations = new Dictionary<int, IJsonMigration>();
        foreach (var migration in migrations)
        {
            ArgumentNullException.ThrowIfNull(migration, nameof(migrations));
            if (migration.FromVersion < 1 || migration.FromVersion >= currentVersion)
            {
                throw new ArgumentException(
                    $"A migration from version {migration.FromVersion} doesn't fit a store at version {currentVersion}.",
                    nameof(migrations));
            }

            if (!_migrations.TryAdd(migration.FromVersion, migration))
            {
                throw new ArgumentException($"Two migrations start at version {migration.FromVersion}.", nameof(migrations));
            }
        }

        var missing = Enumerable.Range(1, currentVersion - 1).Where(v => !_migrations.ContainsKey(v)).ToList();
        if (missing.Count > 0)
        {
            throw new ArgumentException(
                "No migration starts at version " + string.Join(", ", missing) + ".",
                nameof(migrations));
        }

        FilePath = Path.GetFullPath(file);
        StoreName = Path.GetFileNameWithoutExtension(FilePath);
        SnapshotDirectory = Path.GetFullPath(snapshotDirectory ?? Path.Combine(Path.GetDirectoryName(FilePath)!, KitPaths.SnapshotsFolder));
        CurrentVersion = currentVersion;
        SerializerOptions = serializerOptions ?? JsonStoreFormat.Options;
        _backupPath = FilePath + ".bak";
        _tempPath = FilePath + ".tmp";
        _createEmpty = createEmpty;
        _afterRestoreAtLoad = afterRestoreAtLoad;
        _recoveryPage = recoveryPage;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    // What was found where the file or its .bak belongs.
    private enum Found
    {
        Missing,

        // No bytes, or white space only: no data.
        Blank,

        // Something this version can't read as the data: maybe the only copy of it.
        Unreadable
    }

    /// <summary>
    /// Gets the full path of the store file.
    /// </summary>
    public string FilePath { get; }

    /// <summary>
    /// Gets the store's name, the file name without extension (<c>bookmarks</c>); snapshots are named after it.
    /// </summary>
    public string StoreName { get; }

    /// <summary>
    /// Gets the snapshot folder the store looks in when it loads and its file is missing, empty or unreadable with no usable
    /// <c>.bak</c> (<see cref="StoreStatus.RestoredFromSnapshot"/>): <c>&lt;folder of the file&gt;/snapshots</c> unless the constructor
    /// was given another. The snapshot methods without a folder argument use it, and those are the ones plugin code
    /// calls. The overloads that take a folder exist for a folder elsewhere (tests); a Warning says so once when it
    /// isn't this one, since the restore at load can't see snapshots there.
    /// </summary>
    public string SnapshotDirectory { get; }

    /// <summary>
    /// Gets the schema version this build reads and writes.
    /// </summary>
    public int CurrentVersion { get; }

    /// <summary>
    /// Gets the serializer options of the file.
    /// </summary>
    public JsonSerializerOptions SerializerOptions { get; }

    /// <summary>
    /// Gets the current document, an immutable snapshot. Loads the file on first use.
    /// </summary>
    /// <exception cref="PluginException">The file exists but can't be read (503); the next use tries again.</exception>
    public TDoc Current => EnsureLoaded().Document;

    /// <summary>
    /// Gets how the store came up. It doesn't change until the plugin is restarted.
    /// </summary>
    public StoreStatus Status => EnsureLoaded().Status;

    /// <summary>
    /// Gets a value indicating whether the store refuses every write and snapshot: the file comes from a newer plugin
    /// version, upgrading it failed, or it is missing or unreadable with no snapshot to restore (until an admin recovers it,
    /// <see cref="RecoverAsync(string, bool, CancellationToken)"/>). Background writers (maintenance, reconciler, sweeps, workers) check it and stay idle.
    /// </summary>
    public bool IsReadOnly => EnsureLoaded().IsReadOnly;

    /// <summary>
    /// Gets the schema version of the file that was loaded, or <c>null</c> when there was none.
    /// </summary>
    public int? LoadedVersion => EnsureLoaded().LoadedVersion;

    /// <summary>
    /// Gets the schema version the data was upgraded from at load, or <c>null</c> when no upgrade ran.
    /// </summary>
    public int? MigratedFrom => EnsureLoaded().MigratedFrom;

    /// <summary>
    /// Gets one sentence about the status for the settings page's banner and Diagnostics, or <c>null</c> when it is
    /// <see cref="StoreStatus.Ok"/>.
    /// </summary>
    public string? StatusMessage => EnsureLoaded().Message;

    /// <summary>
    /// Gets the marker file that keeps the snapshots, daily and pre-operation, taken before the store last started empty or
    /// was restored from a snapshot at load: <c>&lt;file&gt;.keep-snapshots</c>, next to the store file. Deleting it (or
    /// restoring one of those snapshots) lets them rotate normally again.
    /// </summary>
    public string KeepSnapshotsMarkerPath => FilePath + KeepSnapshotsMarkerSuffix;

    /// <summary>
    /// Gets the marker file naming the snapshot restored last (by <see cref="RestoreSnapshotAsync(string, CancellationToken)"/> or at load) and when:
    /// <c>&lt;file&gt;.last-restore</c>. A restore at load tries the snapshots taken since then first, then that snapshot,
    /// so the <c>restore</c> pre-operation snapshot, the state an admin replaced, isn't put back ahead of them.
    /// </summary>
    public string LastRestoreMarkerPath => FilePath + LastRestoreMarkerSuffix;

    /// <summary>
    /// Gets the time recorded with the kept snapshots, while there are any: the store last started empty
    /// (<see cref="StoreStatus.RecoveredEmpty"/>), was restored from a snapshot at load or by an admin's recovery
    /// (<see cref="StoreStatus.RestoredFromSnapshot"/>), or from a <c>.bak</c> older than a snapshot that holds other
    /// data (<see cref="StoreStatus.RecoveredFromBackup"/>), and no snapshot of those kept has been restored since. The
    /// snapshots there were then, daily and pre-operation, are the last good copies of the data: their names are
    /// recorded in <see cref="KeepSnapshotsMarkerPath"/>, and rotation keeps exactly those, across restarts, until
    /// <see cref="RestoreSnapshotAsync(string, CancellationToken)"/> succeeds with one of them or an admin deletes the marker. The snapshots taken
    /// since rotate as usual, so the kept ones never grow in number until the next incident records the snapshots there
    /// are then. The time is the later of the incident and the newest kept snapshot's time plus a second, so it is
    /// later than every kept snapshot even after the clock moved back (earlier plugin versions keep by this time).
    /// <c>null</c> when nothing is kept.
    /// </summary>
    public DateTime? KeepSnapshotsBeforeUtc
    {
        get
        {
            EnsureLoaded();
            return _kept?.BeforeUtc;
        }
    }

    /// <summary>
    /// Gets how the data was found when the kept snapshots were recorded (<see cref="KeepSnapshotsBeforeUtc"/>):
    /// <see cref="StoreStatus.RecoveredEmpty"/> (it started empty), <see cref="StoreStatus.RestoredFromSnapshot"/> or
    /// <see cref="StoreStatus.RecoveredFromBackup"/>, so a page can say why they are kept; <c>null</c> when nothing is
    /// kept, or the marker is of the older shape, which doesn't say.
    /// </summary>
    public StoreStatus? KeptSnapshotsIncident
    {
        get
        {
            EnsureLoaded();
            return _kept?.Incident;
        }
    }

    /// <summary>
    /// Gets when <see cref="SnapshotAsync(int, CancellationToken)"/> last wrote a snapshot in this process (UTC), or <c>null</c>.
    /// </summary>
    public DateTime? LastSnapshotUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastSnapshotTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// Gets a value indicating whether an admin can recover the data with <see cref="RecoverAsync(string, bool, CancellationToken)"/>: it is missing or can't
    /// be read, and no snapshot could take its place (<see cref="StoreStatus.ReadOnlyDataMissing"/>,
    /// <see cref="StoreStatus.ReadOnlyDataUnreadable"/>).
    /// </summary>
    /// <exception cref="PluginException">503: the file can't be read at all (locked, no access).</exception>
    public bool CanRecover => EnsureLoaded().IsRecoverable;

    /// <summary>
    /// Throws the 503 every <see cref="UpdateAsync"/> throws while the store is read-only (<see cref="IsReadOnly"/>), and
    /// does nothing while it is writable. For a request's write that looks something up before it changes the document:
    /// after a failed upgrade (<see cref="StoreStatus.ReadOnlyMigrationFailed"/>) the store serves an empty stand-in, so
    /// the lookup would answer "not found" for data the untouched file still holds.
    /// </summary>
    /// <exception cref="PluginException">503: the store is read-only, or the file can't be read.</exception>
    public void ThrowIfReadOnly() => ThrowIfReadOnly(EnsureLoaded());

    /// <summary>
    /// Waits until the store can be written: at once while it can, else until an admin recovers the data
    /// (<see cref="RecoverAsync(string, bool, CancellationToken)"/>). A store that is read-only for another reason (a newer version's file, a failed upgrade)
    /// stays so until the plugin restarts, so the wait ends only with <paramref name="cancellationToken"/>. For a background
    /// writer that found the store read-only when it started, such as Bookmarks' clip worker.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>A task that completes once the store can be written.</returns>
    /// <exception cref="PluginException">503: the file can't be read at all (locked, no access).</exception>
    public Task WaitUntilWritableAsync(CancellationToken cancellationToken)
        => EnsureLoaded().IsReadOnly ? _writable.Task.WaitAsync(cancellationToken) : Task.CompletedTask;

    /// <summary>
    /// Changes the document. Changes run one at a time, each on the latest document.
    /// </summary>
    /// <param name="change">
    /// Returns the new document, a new instance at <see cref="CurrentVersion"/>; returning the same instance writes nothing.
    /// Runs once, under the writer lock, so it may capture results in local variables.
    /// </param>
    /// <param name="cancellationToken">Cancels waiting for the writer lock; a started write always finishes.</param>
    /// <returns>The document after the change.</returns>
    /// <exception cref="PluginException">503: the store is read-only, the file can't be read, or the write failed.</exception>
    public async Task<TDoc> UpdateAsync(Func<TDoc, TDoc> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);

        ThrowIfReadOnly(EnsureLoaded());
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = EnsureLoaded();
            var next = change(state.Document);
            if (ReferenceEquals(next, state.Document))
            {
                return next;
            }

            if (next is null)
            {
                throw new InvalidOperationException("A store change returned no document.");
            }

            if (next.Version != CurrentVersion)
            {
                throw new InvalidOperationException(
                    $"A store change returned a document at version {next.Version}; this store writes version {CurrentVersion}.");
            }

            await CommitAsync(next).ConfigureAwait(false);
            _state = state.WithDocument(next);
            return next;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Writes the current document once more, so that its <c>.bak</c> holds it too and no earlier version of the data is
    /// left beside the file (after a deleted user's records go, the <c>.bak</c> the deletion's write
    /// left would still hold them until the next write). Where the save can't keep a <c>.bak</c> (the plain overwrite's
    /// fallback), a <c>.bak</c> left from before is overwritten with the file's bytes, or deleted, so it holds no earlier
    /// version either; a Warning says so when neither can be done. Nothing is written while the store is read-only or before
    /// its file exists.
    /// </summary>
    /// <param name="cancellationToken">Cancels waiting for the writer lock; a started write always finishes.</param>
    /// <returns>Whether no earlier version is left beside the file: <c>false</c> while the store is read-only, or when a stale
    /// <c>.bak</c> couldn't be replaced or deleted.</returns>
    /// <exception cref="PluginException">503: the write failed.</exception>
    public async Task<bool> RefreshBackupAsync(CancellationToken cancellationToken)
    {
        if (EnsureLoaded().IsReadOnly)
        {
            return false;
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = EnsureLoaded();
            if (state.IsReadOnly)
            {
                return false;
            }

            if (!File.Exists(FilePath))
            {
                return !File.Exists(_backupPath);
            }

            await CommitAsync(state.Document).ConfigureAwait(false);
            return ClearStaleBackup();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Takes the daily snapshot in the store's own <see cref="SnapshotDirectory"/> and rotates the oldest out
    /// (<see cref="SnapshotAsync(string, int, CancellationToken)"/> has the rules).
    /// </summary>
    /// <param name="keep">How many snapshots to keep (<c>SnapshotsToKeep</c>); 0 disables snapshots.</param>
    /// <param name="cancellationToken">Cancels waiting for another snapshot to finish.</param>
    /// <returns>The new snapshot's path, or <c>null</c> when none was written.</returns>
    public Task<string?> SnapshotAsync(int keep, CancellationToken cancellationToken)
        => SnapshotAsync(SnapshotDirectory, keep, cancellationToken);

    /// <summary>
    /// Writes the current document to <c>&lt;directory&gt;/&lt;store&gt;-&lt;yyyyMMdd-HHmmss&gt;.json</c> and deletes the
    /// store's oldest snapshots there, keeping <paramref name="keep"/>. Does nothing while the store is
    /// read-only, so empty snapshots never rotate the good ones out, and nothing when <paramref name="keep"/> is 0.
    /// </summary>
    /// <remarks>
    /// When the store started empty (<see cref="StoreStatus.RecoveredEmpty"/>: empty files moved aside, or an admin's
    /// choice) or was restored from a snapshot at load or by an admin (<see cref="StoreStatus.RestoredFromSnapshot"/>),
    /// or from a <c>.bak</c> older than a snapshot holding other data, the snapshots there were then are the last good
    /// copies of the data. Snapshots are still written, but only the ones taken since then are rotated; every one there
    /// was then is kept, pre-operation ones too (<see cref="PreOpSnapshotAsync(string, CancellationToken)"/>).
    /// Their names are recorded in the <see cref="KeepSnapshotsMarkerPath"/> marker, so the protection survives
    /// restarts (also once the store has been written again and loads as <see cref="StoreStatus.Ok"/>), until
    /// <see cref="RestoreSnapshotAsync(string, CancellationToken)"/> succeeds with one of them or an admin deletes the marker (by name); one
    /// Warning per process says so. A snapshot dated more than a day after now is never rotated out
    /// (<see cref="SnapshotRotation.FutureTolerance"/>).
    /// </remarks>
    /// <param name="directory">The snapshot folder, normally <c>&lt;data folder&gt;/snapshots</c>.</param>
    /// <param name="keep">How many snapshots to keep (<c>SnapshotsToKeep</c>); 0 disables snapshots.</param>
    /// <param name="cancellationToken">Cancels waiting for another snapshot to finish.</param>
    /// <returns>The new snapshot's path, or <c>null</c> when none was written.</returns>
    public async Task<string?> SnapshotAsync(string directory, int keep, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentOutOfRangeException.ThrowIfNegative(keep);

        var state = EnsureLoaded();
        if (state.IsReadOnly)
        {
            _logger.LogDebug("Skipped the snapshot of {File}: the store is read-only ({Status})", FilePath, state.Status);
            return null;
        }

        if (keep == 0)
        {
            return null;
        }

        WarnUnlessSnapshotDirectory(directory);
        await _snapshotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var utc = _timeProvider.GetUtcNow().UtcDateTime;
            var path = await WriteSnapshotFileAsync(directory, SnapshotRotation.NewPath(directory, StoreName, ".json", utc)).ConfigureAwait(false);

            ReleaseIfNoneIsLeft(directory);
            var kept = WarnOfKeptSnapshots(directory);
            var deleted = SnapshotRotation.Rotate(directory, StoreName, ".json", keep, _logger, nowUtc: utc, keepNames: kept?.Names);
            Interlocked.Exchange(ref _lastSnapshotTicks, utc.Ticks);
            _logger.LogInformation("Wrote the snapshot {Snapshot} of {File}; rotation deleted {Deleted} older snapshots", Path.GetFileName(path), FilePath, deleted.Count);
            return path;
        }
        finally
        {
            _snapshotLock.Release();
        }
    }

    /// <summary>
    /// Takes a pre-operation snapshot before a risky operation, in the <c>pre-op</c> sub-folder of the store's own
    /// <see cref="SnapshotDirectory"/> (<see cref="PreOpSnapshotAsync(string, string, CancellationToken)"/> has the rules).
    /// </summary>
    /// <param name="operation">One of <see cref="SnapshotOperations.All"/>.</param>
    /// <param name="cancellationToken">Cancels waiting for another snapshot to finish.</param>
    /// <returns>The new snapshot's path, or <c>null</c> when none was written.</returns>
    public Task<string?> PreOpSnapshotAsync(string operation, CancellationToken cancellationToken)
        => PreOpSnapshotAsync(SnapshotDirectory, operation, spare: null, cancellationToken);

    /// <summary>
    /// Takes a pre-operation snapshot (<see cref="PreOpSnapshotAsync(string, CancellationToken)"/>) and gives its file
    /// name, the form an owner's <c>SnapshotBeforeAsync</c> answers and a report shows.
    /// </summary>
    /// <param name="operation">One of <see cref="SnapshotOperations.All"/>.</param>
    /// <param name="cancellationToken">Cancels waiting for another snapshot to finish.</param>
    /// <returns>The new snapshot's file name, or <c>null</c> when none was written (a read-only store).</returns>
    public async Task<string?> PreOpSnapshotNameAsync(string operation, CancellationToken cancellationToken)
        => await PreOpSnapshotAsync(operation, cancellationToken).ConfigureAwait(false) is { } path
            ? Path.GetFileName(path)
            : null;

    /// <summary>
    /// Takes a pre-operation snapshot before a risky operation:
    /// <c>&lt;directory&gt;/pre-op/&lt;store&gt;-&lt;operation&gt;-&lt;yyyyMMdd-HHmmss&gt;.json</c>, rotated separately
    /// from the daily snapshots (the newest <see cref="SnapshotOperations.ToKeep"/> are kept), so retries never push
    /// the daily ones out. Like the daily ones, the pre-operation snapshots kept since the data was last missing or
    /// unreadable (<see cref="KeepSnapshotsBeforeUtc"/>) are all kept and only the later ones rotate. Does nothing
    /// while the store is read-only.
    /// </summary>
    /// <param name="directory">The snapshot folder (not its <c>pre-op</c> sub-folder).</param>
    /// <param name="operation">One of <see cref="SnapshotOperations.All"/>.</param>
    /// <param name="cancellationToken">Cancels waiting for another snapshot to finish.</param>
    /// <returns>The new snapshot's path, or <c>null</c> when none was written.</returns>
    public Task<string?> PreOpSnapshotAsync(string directory, string operation, CancellationToken cancellationToken)
        => PreOpSnapshotAsync(directory, operation, spare: null, cancellationToken);

    /// <summary>
    /// Lists the snapshots in the store's own <see cref="SnapshotDirectory"/>, daily and pre-operation ones, newest
    /// first, for <c>GET /&lt;Route&gt;/Admin/Snapshots</c>.
    /// </summary>
    /// <returns>The snapshots.</returns>
    public IReadOnlyList<StoreSnapshotInfo> ListSnapshots() => ListSnapshots(SnapshotDirectory);

    /// <summary>
    /// Lists the store's snapshots in a folder, daily and pre-operation ones, newest first, for <c>GET
    /// /&lt;Route&gt;/Admin/Snapshots</c>. Each one's schema version is read from the start of the file.
    /// </summary>
    /// <param name="directory">The snapshot folder.</param>
    /// <returns>The snapshots.</returns>
    public IReadOnlyList<StoreSnapshotInfo> ListSnapshots(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        EnsureLoaded();
        var kept = _kept;
        return SnapshotRotation.List(directory, StoreName, ".json")
            .Select(s => new StoreSnapshotInfo(s.Name, SnapshotKind.Daily, null, s.Utc, s.Size, PeekVersion(s.Path), kept?.Keeps(s) == true))
            .Concat(SnapshotRotation.ListPreOp(directory, StoreName, ".json")
                .Select(s => new StoreSnapshotInfo(s.Name, SnapshotKind.PreOp, s.Operation, s.Utc, s.Size, PeekVersion(s.Path), kept?.Keeps(s) == true)))
            .OrderByDescending(s => s.Utc)
            .ThenBy(s => s.Kind)
            .ToList();
    }

    /// <summary>
    /// Lists the copies of the store file kept next to it until an admin deletes them (listed on the Diagnostics tab),
    /// newest first: each <c>&lt;file&gt;.v&lt;N&gt;-&lt;yyyyMMddHHmmss&gt;</c> made before an upgrade, the file to put
    /// back to use the previous plugin version again, and each <c>&lt;file&gt;.corrupt-&lt;yyyyMMddHHmmss&gt;</c> moved
    /// aside because it couldn't be read. A name made unique with <c>-1</c>, <c>-2</c>, … counts too; any other file
    /// doesn't, such as the <c>.tmp</c> a copy is written to before it gets its name (a kill can leave one; the next
    /// upgrade deletes it). Only the folder is read, never the files, and the store isn't loaded: a first load that
    /// upgrades adds a copy.
    /// </summary>
    /// <returns>The kept files; none when the folder doesn't exist or can't be listed.</returns>
    public IReadOnlyList<StoreKeptFile> ListKeptFiles()
    {
        var directory = Path.GetDirectoryName(FilePath)!;
        var prefix = Path.GetFileName(FilePath) + ".";
        var kept = new List<StoreKeptFile>();
        try
        {
            if (!Directory.Exists(directory))
            {
                return kept;
            }

            foreach (var path in Directory.EnumerateFiles(directory, prefix + "*"))
            {
                var name = Path.GetFileName(path);
                if (name.Length > prefix.Length
                    && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && TryParseKeptName(name.AsSpan(prefix.Length), out var kind, out var version, out var utc))
                {
                    kept.Add(new StoreKeptFile(name, kind, version, utc, new FileInfo(path).Length));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not list the kept copies of {File}", FilePath);
        }

        return kept.OrderByDescending(f => f.Utc).ThenByDescending(f => f.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// <i>Restore snapshot</i> in the running server, from the store's own <see cref="SnapshotDirectory"/>
    /// (<see cref="RestoreSnapshotAsync(string, string, CancellationToken)"/> has the rules and the errors).
    /// </summary>
    /// <param name="name">A daily or pre-operation snapshot's file name, as <see cref="ListSnapshots()"/> gives it.</param>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>What was restored, the safety snapshot, and whether earlier snapshots are still kept.</returns>
    public Task<SnapshotRestoreResult> RestoreSnapshotAsync(string name, CancellationToken cancellationToken)
        => RestoreSnapshotAsync(SnapshotDirectory, name, cancellationToken);

    /// <summary>
    /// <i>Restore snapshot</i> in the running server: replaces the document with a snapshot's,
    /// after a pre-operation snapshot of the current state, whose rotation never deletes the snapshot being restored. An
    /// older snapshot goes through the store's migrations first. When the snapshot is one of those kept since the data was
    /// last missing or unreadable (<see cref="KeepSnapshotsBeforeUtc"/>; <see cref="StoreSnapshotInfo.Kept"/>), the data is
    /// back and the kept snapshots rotate normally again; restoring a snapshot taken since leaves them protected, whatever
    /// its name's date, and the result says so.
    /// The restore is recorded in <see cref="LastRestoreMarkerPath"/>. The plugin then runs its verify sweep, if it has one.
    /// </summary>
    /// <param name="directory">The snapshot folder.</param>
    /// <param name="name">A daily or pre-operation snapshot's file name, as <see cref="ListSnapshots()"/> gives it.</param>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>What was restored, the safety snapshot, and whether earlier snapshots are still kept.</returns>
    /// <exception cref="PluginException">404 no snapshot of this store has that name; 409 the snapshot is from a newer
    /// plugin version or can't be read, or the store is read-only; 503 the write failed.</exception>
    public async Task<SnapshotRestoreResult> RestoreSnapshotAsync(string directory, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ThrowIfReadOnlyForAdmin();

        var (snapshot, version, document) = await ReadSnapshotFileAsync(directory, name, cancellationToken).ConfigureAwait(false);

        // The safety snapshot's rotation spares the snapshot being restored (the oldest pre-operation one, say), so it is
        // still there if the write below fails, and still listed after it succeeds.
        var safety = await PreOpSnapshotAsync(directory, SnapshotOperations.Restore, snapshot.Operation is null ? null : snapshot.Name, cancellationToken).ConfigureAwait(false);
        await UpdateAsync(_ => document, cancellationToken).ConfigureAwait(false);
        RememberRestore(snapshot);

        // Only one of the snapshots kept since the data was missing or unreadable brings the data back; after restoring
        // one taken since (empty, or nearly: "Start empty, then import" undone with its import snapshot), the kept ones
        // stay protected, whatever its name's date says (the clock may have been behind).
        var kept = _kept;
        if (kept is not null && kept.ReleasedBy(snapshot))
        {
            ReleaseKeptSnapshots();
        }
        else if (kept is not null)
        {
            _logger.LogWarning(
                "{Snapshot} isn't one of the {Count} snapshots kept since {File} was found missing or unreadable on {SinceUtc} UTC (it was taken since, or its date can't tell); those are still kept until one of them is restored",
                snapshot.Name,
                kept.Names.Count,
                FilePath,
                kept.SinceUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        }

        var keepBefore = KeepSnapshotsBeforeUtc;

        _logger.LogWarning(
            "Restored {File} from the snapshot {Snapshot} (schema {Version}); the state before was saved as {Safety}",
            FilePath,
            snapshot.Name,
            version,
            safety is null ? "(none)" : Path.GetFileName(safety));
        return new SnapshotRestoreResult(snapshot.Name, safety is null ? null : Path.GetFileName(safety), version, version < CurrentVersion ? version : null, keepBefore);
    }

    /// <summary>
    /// Reads a snapshot in the store's own <see cref="SnapshotDirectory"/> as a restore would, without restoring it
    /// (<see cref="ReadSnapshotAsync(string, string, CancellationToken)"/> has the errors).
    /// </summary>
    /// <param name="name">A daily or pre-operation snapshot's file name, as <see cref="ListSnapshots()"/> gives it.</param>
    /// <param name="cancellationToken">Cancels reading.</param>
    /// <returns>The document, at the current version.</returns>
    public Task<TDoc> ReadSnapshotAsync(string name, CancellationToken cancellationToken)
        => ReadSnapshotAsync(SnapshotDirectory, name, cancellationToken);

    /// <summary>
    /// Reads a snapshot's document as <see cref="RestoreSnapshotAsync(string, CancellationToken)"/> would restore it (an older one upgraded), without
    /// restoring it: for a dry run, or for a plugin's check of what a restore would change.
    /// </summary>
    /// <param name="directory">The snapshot folder.</param>
    /// <param name="name">A daily or pre-operation snapshot's file name, as <see cref="ListSnapshots()"/> gives it.</param>
    /// <param name="cancellationToken">Cancels reading.</param>
    /// <returns>The document, at the current version.</returns>
    /// <exception cref="PluginException">404 no snapshot of this store has that name; 409 the snapshot is from a newer
    /// plugin version or can't be read; 503 the file couldn't be read.</exception>
    public async Task<TDoc> ReadSnapshotAsync(string directory, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        return (await ReadSnapshotFileAsync(directory, name, cancellationToken).ConfigureAwait(false)).Document;
    }

    /// <summary>
    /// An admin's way out of missing or unreadable data, with the snapshots of the store's own
    /// <see cref="SnapshotDirectory"/> (<see cref="RecoverAsync(string, string, bool, CancellationToken)"/> has the
    /// rules and the errors).
    /// </summary>
    /// <param name="snapshotName">A daily or pre-operation snapshot's file name, as <see cref="ListSnapshots()"/> gives it; <c>null</c> to start empty.</param>
    /// <param name="startEmpty">Start empty instead of restoring a snapshot.</param>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>What was restored, or that the data started empty, and what was moved aside.</returns>
    public Task<StoreRecoveryResult> RecoverAsync(string? snapshotName, bool startEmpty, CancellationToken cancellationToken)
        => RecoverAsync(SnapshotDirectory, snapshotName, startEmpty, cancellationToken);

    /// <summary>
    /// An admin's way out of <see cref="StoreStatus.ReadOnlyDataMissing"/> and
    /// <see cref="StoreStatus.ReadOnlyDataUnreadable"/> (as the SQLite database's <c>RecoverAsync(snapshot | null,
    /// startEmpty)</c>): the snapshot named is restored, or with <paramref name="startEmpty"/> the data starts empty,
    /// the only way it does where data may be lost. Whatever is found where the file and its <c>.bak</c> belong (what
    /// couldn't be read) is moved aside first as <c>&lt;file&gt;.corrupt-&lt;ts&gt;</c>, never overwritten or deleted,
    /// and every snapshot there is, daily and pre-operation, is kept by <see cref="KeepSnapshotsMarkerPath"/> until one
    /// of them is restored (the snapshots that couldn't be used may be the only copies of some data). A restored
    /// snapshot is read and checked first (an older one upgraded), goes through the plugin's <c>afterRestoreAtLoad</c>
    /// step as at load, and is recorded in <see cref="LastRestoreMarkerPath"/>. The store is writable at once
    /// (<see cref="StoreStatus.RestoredFromSnapshot"/> or <see cref="StoreStatus.RecoveredEmpty"/>, with a banner
    /// saying an admin chose it, until the plugin restarts), and <see cref="WaitUntilWritableAsync"/> ends. One Warning
    /// says what was done. The plugin then runs its verify sweep, if it has one.
    /// </summary>
    /// <param name="directory">The snapshot folder (<see cref="SnapshotDirectory"/>).</param>
    /// <param name="snapshotName">A daily or pre-operation snapshot's file name, as <see cref="ListSnapshots()"/> gives it; <c>null</c> to start empty.</param>
    /// <param name="startEmpty">Start empty instead of restoring a snapshot.</param>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>What was restored, or that the data started empty, and what was moved aside.</returns>
    /// <exception cref="PluginException">400 neither or both of a snapshot and <paramref name="startEmpty"/>; 404 no snapshot
    /// of this store has that name; 409 the data isn't missing or unreadable (<see cref="StoreMessages.NothingToRecover"/>),
    /// a readable data file or <c>.bak</c> is in place now (put back while the server runs:
    /// <see cref="StoreMessages.ReadableFileInPlace"/>; a restart uses it), or the snapshot is from a newer plugin version,
    /// can't be read, holds no data, or the server may not read it; 503 the snapshot couldn't be read just now, or the write
    /// failed, and nothing was changed.</exception>
    public async Task<StoreRecoveryResult> RecoverAsync(string directory, string? snapshotName, bool startEmpty, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var name = string.IsNullOrWhiteSpace(snapshotName) ? null : snapshotName.Trim();
        if (startEmpty == (name is not null))
        {
            throw PluginException.Invalid(startEmpty ? "Choose a snapshot to restore or start empty, not both." : "Choose a snapshot to restore, or start empty.");
        }

        ThrowUnlessRecoverable(EnsureLoaded());
        WarnUnlessSnapshotDirectory(directory);
        StoreSnapshot? snapshot = null;
        var version = 0;
        var document = startEmpty ? CreateEmpty() : null;
        if (name is not null)
        {
            snapshot = FindSnapshot(directory, name);
            (version, document) = ReadForRecovery(snapshot);
        }

        StoreRecoveryResult result;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_loadLock)
            {
                // The state can't change while the writer lock is held, but it is only ever read under the load lock here.
                var state = _state ?? throw new InvalidOperationException("The store isn't loaded.");
                ThrowUnlessRecoverable(state);

                // The state says what was found at load; an admin may have put a readable file back since, which this
                // would move aside as unreadable.
                ThrowIfReadableFileInPlace();
                if (snapshot is not null)
                {
                    document = AfterRestoreAtLoad(document!, snapshot);
                }

                var moved = CommitRecovery(document!).Select(p => Path.GetFileName(p)).ToList();
                if (snapshot is not null)
                {
                    RememberRestore(snapshot);
                }

                var reason = state.Reason ?? "The data was missing";
                var keepBefore = KeepEverySnapshot(_timeProvider.GetUtcNow().UtcDateTime, reason, snapshot is null ? StoreStatus.RecoveredEmpty : StoreStatus.RestoredFromSnapshot, _kept);
                var kept = moved.Count == 0 ? string.Empty : " What was found in its place is kept as " + string.Join(" and ", moved) + ".";
                var marker = Path.GetFileName(KeepSnapshotsMarkerPath);
                var keptNote = keepBefore is null ? string.Empty : " Every snapshot is kept until you restore one of them (or delete " + marker + ").";
                if (snapshot is null)
                {
                    _logger.LogWarning(
                        "An admin started {File} empty: {Reason}. Moved aside: {Moved}. {Kept}",
                        FilePath,
                        reason,
                        moved.Count == 0 ? "nothing" : string.Join(", ", moved),
                        keepBefore is null ? "There is no snapshot to keep." : "Every snapshot in " + SnapshotDirectory + " is kept until one of them is restored or " + marker + " is deleted.");
                    _state = new LoadedState(
                        document!,
                        StoreStatus.RecoveredEmpty,
                        null,
                        null,
                        reason + "; an admin chose to start empty." + kept + keptNote);
                }
                else
                {
                    _logger.LogWarning(
                        "An admin restored {File} from the snapshot {Snapshot} taken {SnapshotUtc} UTC (schema {Version}): {Reason}. Moved aside: {Moved}. Every snapshot in {Directory} is kept until one of them is restored or {Marker} is deleted",
                        FilePath,
                        snapshot.Name,
                        snapshot.Utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        version,
                        reason,
                        moved.Count == 0 ? "nothing" : string.Join(", ", moved),
                        SnapshotDirectory,
                        marker);
                    _state = new LoadedState(
                        document!,
                        StoreStatus.RestoredFromSnapshot,
                        version,
                        version < CurrentVersion ? version : null,
                        string.Create(CultureInfo.InvariantCulture, $"{reason}; an admin restored the data from the snapshot {snapshot.Name} taken {snapshot.Utc:yyyy-MM-dd HH:mm} UTC, so changes made after it are missing.")
                            + kept + keptNote);
                }

                result = new StoreRecoveryResult(snapshot?.Name, snapshot?.Utc, snapshot is null ? null : version, snapshot is not null && version < CurrentVersion ? version : null, moved, keepBefore);
            }
        }
        finally
        {
            _writeLock.Release();
        }

        _writable.TrySetResult();
        return result;
    }

    /// <summary>
    /// Gets the data for an export's <c>Data</c> with the schema version it is at, for <c>ExportEnvelope.Create</c>.
    /// Normally the current document at <see cref="CurrentVersion"/>. While the file comes from a newer plugin version
    /// (<see cref="StoreStatus.ReadOnlyNewerVersion"/>), the file's own JSON as it was loaded, at its version, so
    /// nothing this version can't read is lost and that version can import it (export still works).
    /// </summary>
    /// <returns>The data and its schema version.</returns>
    /// <exception cref="PluginException">503: the file can't be read, or its upgrade failed
    /// (<see cref="StoreStatus.ReadOnlyMigrationFailed"/>: the store holds nothing faithful to export; the unchanged file
    /// and its <c>.v&lt;N&gt;</c> copy are the backup), or it is missing or unreadable and no snapshot could be restored
    /// (<see cref="StoreStatus.ReadOnlyDataMissing"/>, <see cref="StoreStatus.ReadOnlyDataUnreadable"/>: the snapshots, and
    /// the unreadable file, are the backup).</exception>
    public StoreExportData ExportData()
    {
        var state = EnsureLoaded();
        switch (state.Status)
        {
            case StoreStatus.ReadOnlyMigrationFailed:
                throw new PluginException(PluginErrorKind.Unavailable, StoreMessages.ExportMigrationFailed);
            case StoreStatus.ReadOnlyDataMissing:
                throw new PluginException(PluginErrorKind.Unavailable, StoreMessages.ExportDataMissing);
            case StoreStatus.ReadOnlyDataUnreadable:
                throw new PluginException(PluginErrorKind.Unavailable, StoreMessages.ExportDataUnreadable);
            case StoreStatus.ReadOnlyNewerVersion when state.NewerFile is { } newer && state.LoadedVersion is { } version:
                try
                {
                    return new StoreExportData(version, ParseObject(JsonStoreFormat.SkipByteOrderMark(newer)));
                }
                catch (JsonException ex)
                {
                    _logger.LogError(ex, "Could not export {File}: the file of a newer plugin version isn't a JSON object", FilePath);
                    throw new PluginException(PluginErrorKind.Unavailable, StoreMessages.ExportNewerUnreadable, ex);
                }

            default:
                return new StoreExportData(CurrentVersion, (JsonObject)JsonSerializer.SerializeToNode(state.Document, SerializerOptions)!);
        }
    }

    /// <summary>
    /// Reads data of this store's shape written at a schema version, such as an export envelope's <c>Data</c>: an older
    /// version goes through the store's migrations, a newer one is refused. The node isn't changed.
    /// </summary>
    /// <param name="data">The document as JSON.</param>
    /// <param name="schemaVersion">The version it was written at (the envelope's <c>SchemaVersion</c>).</param>
    /// <param name="source">What the data is, for messages ("The export").</param>
    /// <returns>The document at the current version.</returns>
    /// <exception cref="PluginException">409 a newer schema version; 400 the data can't be read at its version.</exception>
    public TDoc ReadData(JsonObject data, int schemaVersion, string source = "The export")
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfLessThan(schemaVersion, 1);

        if (data[JsonStoreFormat.VersionProperty] is JsonValue declared
            && (!declared.TryGetValue<int>(out var dataVersion) || dataVersion != schemaVersion))
        {
            throw PluginException.Invalid(string.Create(CultureInfo.InvariantCulture, $"{source}'s data says it is at another schema version than {schemaVersion}."));
        }

        return Upgrade((JsonObject)data.DeepClone(), schemaVersion, PluginErrorKind.Invalid, source);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _writeLock.Dispose();
        _snapshotLock.Dispose();
    }

    // The kit's admin data operations (restore, import, remap, apply policy) answer 409 while the store is read-only,
    // as the kit's Remap does; ordinary writes keep the 503 of ThrowIfReadOnly.
    internal void ThrowIfReadOnlyForAdmin()
    {
        var state = EnsureLoaded();
        if (state.IsReadOnly)
        {
            throw PluginException.Conflict(state.Message ?? ReadOnlyMessage(state.Status) ?? StoreMessages.MigrationFailed);
        }
    }

    private static string? ReadOnlyMessage(StoreStatus status) => status switch
    {
        StoreStatus.ReadOnlyNewerVersion => StoreMessages.NewerVersion,
        StoreStatus.ReadOnlyMigrationFailed => StoreMessages.MigrationFailed,
        StoreStatus.ReadOnlyDataMissing => StoreMessages.DataMissing,
        StoreStatus.ReadOnlyDataUnreadable => StoreMessages.DataUnreadable,
        _ => null
    };

    private static void ThrowUnlessRecoverable(LoadedState state)
    {
        if (!state.IsRecoverable)
        {
            throw PluginException.Conflict(StoreMessages.NothingToRecover);
        }
    }

    // A user who isn't an admin can't open the plugin's settings page or install a version: the 503 tells them to ask
    // the admin instead (PluginExceptionFilterAttribute picks the sentence).
    private static void ThrowIfReadOnly(LoadedState state)
    {
        if (state.IsReadOnly)
        {
            throw new PluginException(PluginErrorKind.Unavailable, ReadOnlyMessage(state.Status) ?? StoreMessages.MigrationFailed)
            {
                NonAdminMessage = StoreMessages.ReadOnlyForUsers(state.Status)
            };
        }
    }

    private static string UniquePath(string path)
    {
        var candidate = path;
        for (var n = 1; File.Exists(candidate); n++)
        {
            candidate = string.Create(CultureInfo.InvariantCulture, $"{path}-{n}");
        }

        return candidate;
    }

    // What follows "<file>." in a kept copy's name: "v<N>-<yyyyMMddHHmmss>" or "corrupt-<yyyyMMddHHmmss>", each maybe with
    // UniquePath's "-<n>".
    private static bool TryParseKeptName(ReadOnlySpan<char> rest, out StoreKeptFileKind kind, out int? version, out DateTime utc)
    {
        const string Corrupt = "corrupt-";
        kind = StoreKeptFileKind.PreUpgradeCopy;
        version = null;
        utc = default;
        if (rest.StartsWith(Corrupt, StringComparison.Ordinal))
        {
            kind = StoreKeptFileKind.Corrupt;
            rest = rest[Corrupt.Length..];
        }
        else if (rest.Length > 1 && rest[0] == 'v')
        {
            var dash = rest.IndexOf('-');
            if (dash < 2 || !int.TryParse(rest[1..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
            {
                return false;
            }

            version = parsed;
            rest = rest[(dash + 1)..];
        }
        else
        {
            return false;
        }

        if (rest.Length < FileTimestampFormat.Length
            || !DateTime.TryParseExact(rest[..FileTimestampFormat.Length], FileTimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc))
        {
            return false;
        }

        var suffix = rest[FileTimestampFormat.Length..];
        return suffix.IsEmpty
            || (suffix.Length > 1 && suffix[0] == '-' && int.TryParse(suffix[1..], NumberStyles.None, CultureInfo.InvariantCulture, out _));
    }

    private static JsonObject ParseObject(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var root = JsonNode.Parse(utf8) as JsonObject ?? throw new JsonException("The file is not a JSON object.");

            // JsonObject builds its property table lazily and refuses a name that appears twice; do it here.
            _ = root.Count;
            return root;
        }
        catch (ArgumentException ex)
        {
            throw new JsonException(ex.Message, ex);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete the temporary file {Path}", path);
        }
    }

    // Reads the Version at the start of a snapshot, or null when it isn't there (a store writes it first) or can't be read.
    private static int? PeekVersion(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[(int)Math.Min(stream.Length, VersionPeekBytes)];
            stream.ReadExactly(buffer);
            var reader = new Utf8JsonReader(JsonStoreFormat.SkipByteOrderMark(buffer), isFinalBlock: buffer.Length == stream.Length, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isVersion = reader.ValueTextEquals(JsonStoreFormat.VersionProperty);
                if (!reader.Read())
                {
                    return null;
                }

                if (isVersion)
                {
                    return reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var version) && version >= 1 ? version : null;
                }

                if (!reader.TrySkip())
                {
                    return null;
                }
            }

            // No Version property in a complete file: version 1.
            return reader.TokenType == JsonTokenType.EndObject ? 1 : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or EndOfStreamException)
        {
            return null;
        }
    }

    // A document written at an older version goes through the migrations; a newer one is refused. Errors are PluginExceptions.
    private TDoc Upgrade(JsonObject root, int version, PluginErrorKind unreadable, string source)
    {
        if (version > CurrentVersion)
        {
            throw PluginException.Conflict(string.Create(
                CultureInfo.InvariantCulture,
                $"{source} was written by a newer plugin version (schema {version}; this version reads up to {CurrentVersion}). Install that version to use it."));
        }

        var step = version;
        try
        {
            root[JsonStoreFormat.VersionProperty] = version;
            for (; step < CurrentVersion; step++)
            {
                _migrations[step].Apply(root);
                root[JsonStoreFormat.VersionProperty] = step + 1;
            }

            var document = root.Deserialize<TDoc>(SerializerOptions) ?? throw new JsonException("It holds no document.");
            if (document.Version != CurrentVersion)
            {
                throw new JsonException(string.Create(CultureInfo.InvariantCulture, $"It reads as version {document.Version}."));
            }

            return document;
        }
        catch (Exception ex) when (ex is not PluginException and not OutOfMemoryException)
        {
            var what = step < CurrentVersion
                ? string.Create(CultureInfo.InvariantCulture, $"the upgrade from schema {step} to {step + 1} failed")
                : string.Create(CultureInfo.InvariantCulture, $"it can't be read at schema {CurrentVersion}");
            _logger.LogWarning(ex, "{Source} for {File} couldn't be read: {What}", source, FilePath, what);
            throw new PluginException(unreadable, source + " couldn't be read: " + what + " (" + ex.Message + ")", ex);
        }
    }

    // Synchronous commit, for the save right after an upgrade, which runs inside the load lock.
    private void Commit(TDoc document)
    {
        try
        {
            CreateDirectory();
            using (var stream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None, WriteBufferSize))
            {
                JsonSerializer.Serialize(stream, document, SerializerOptions);
                stream.Flush(flushToDisk: true);
            }

            ReplaceFile();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw WriteFailed(ex);
        }
        catch
        {
            TryDelete(_tempPath);
            throw;
        }
    }

    // Writes the document to disk and only then lets the caller publish it, so memory never gets ahead of the file.
    // Deliberately not cancellable: once a write has started it should finish.
    private async Task CommitAsync(TDoc document)
    {
        try
        {
            CreateDirectory();
            var stream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None, WriteBufferSize, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(stream, document, SerializerOptions, CancellationToken.None).ConfigureAwait(false);

                // Make sure the data is on disk before the swap, so a power cut can't leave an empty file.
#pragma warning disable CA1849 // FlushAsync can't force the write through to disk.
                stream.Flush(flushToDisk: true);
#pragma warning restore CA1849
            }

            ReplaceFile();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw WriteFailed(ex);
        }
        catch
        {
            TryDelete(_tempPath);
            throw;
        }
    }

    // RefreshBackupAsync, after its write (under the writer lock): a .bak whose bytes aren't the file's (the save fell back to
    // a plain overwrite, so .bak is from before) is overwritten with the file's bytes, else deleted; false, with a Warning,
    // when neither works.
    private bool ClearStaleBackup()
    {
        try
        {
            if (!File.Exists(_backupPath) || File.ReadAllBytes(_backupPath).AsSpan().SequenceEqual(File.ReadAllBytes(FilePath)))
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not compare {Backup} with {File}", _backupPath, FilePath);
        }

        try
        {
            File.Copy(FilePath, _backupPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not overwrite {Backup} with {File}", _backupPath, FilePath);
        }

        try
        {
            File.Delete(_backupPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "{Backup} holds an earlier version of {File} and couldn't be overwritten or deleted; delete it by hand", _backupPath, FilePath);
            return false;
        }
    }

    private void CreateDirectory()
    {
        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private void ReplaceFile()
    {
        if (!File.Exists(FilePath))
        {
            File.Move(_tempPath, FilePath);
            return;
        }

        try
        {
            File.Replace(_tempPath, FilePath, _backupPath, ignoreMetadataErrors: true);
        }
        catch (IOException ex)
        {
            // Some file systems don't support replacing with a backup, and a read-only or open .bak can't be replaced;
            // a plain overwrite is still atomic. .bak then goes stale, which weakens recovery: say so once, as a Warning.
            File.Move(_tempPath, FilePath, overwrite: true);
            if (Interlocked.Exchange(ref _replaceFallbackLogged, 1) == 0)
            {
                _logger.LogWarning(
                    ex,
                    "Could not save {File} with a backup; overwrote it instead, so {Backup} is no longer kept up to date. Check that the backup isn't read-only or open in another program",
                    FilePath,
                    _backupPath);
            }
            else
            {
                _logger.LogDebug(ex, "Could not save {File} with a backup; overwrote it instead", FilePath);
            }
        }
    }

    private PluginException WriteFailed(Exception ex)
    {
        TryDelete(_tempPath);
        _logger.LogError(ex, "Could not save {File}; nothing was changed", FilePath);
        return new PluginException(PluginErrorKind.Unavailable, StoreMessages.WriteFailed, ex);
    }

    // Parse's outcome: Error set, or the version, with the document at the current version.
    private readonly record struct Parsed(int Version, TDoc? Document, JsonException? Error);

    // MovedTo: where it was moved (<file>.corrupt-<ts>), or null while it is in place (or missing); Error: why an unreadable
    // one couldn't be read.
    private sealed record Slot(Found Kind, string? MovedTo = null, JsonException? Error = null)
    {
        public static Slot Missing { get; } = new(Found.Missing);

        public bool InPlace => Kind == Found.Unreadable && MovedTo is null;
    }

    // What ChooseSnapshot found (RecoveryCandidates' order): the snapshot that reads and holds data, with its document at the
    // current version and its own version; those passed over before it, and why; those that may hold data but can't be used;
    // those that hold none; those dated in the future; how many there were.
    private sealed record SnapshotChoice(
        StoreSnapshot? Snapshot,
        TDoc? Document,
        int Version,
        List<string> Passed,
        List<string> Unusable,
        List<string> NoData,
        List<StoreSnapshot> Future,
        int Count);

    private sealed class LoadedState
    {
        public LoadedState(TDoc document, StoreStatus status, int? loadedVersion, int? migratedFrom, string? message, byte[]? newerFile = null, string? reason = null, bool keepsSnapshots = false)
        {
            Document = document;
            Status = status;
            LoadedVersion = loadedVersion;
            MigratedFrom = migratedFrom;
            Message = message;
            NewerFile = newerFile;
            Reason = reason;
            KeepsSnapshots = keepsSnapshots;
        }

        public TDoc Document { get; }

        public StoreStatus Status { get; }

        public int? LoadedVersion { get; }

        public int? MigratedFrom { get; }

        public string? Message { get; }

        // ReadOnlyNewerVersion: the file as it was read, which an export passes on unchanged.
        public byte[]? NewerFile { get; }

        // ReadOnlyDataMissing and ReadOnlyDataUnreadable: what happened to the file and its .bak, the banner's first sentence,
        // which an admin's recovery repeats.
        public string? Reason { get; }

        // RecoveredFromBackup with a newer snapshot holding other data (NoteNewerSnapshot): the load records the kept snapshots,
        // as RecoveredEmpty and RestoredFromSnapshot do.
        public bool KeepsSnapshots { get; }

        public bool IsReadOnly => Status is StoreStatus.ReadOnlyNewerVersion or StoreStatus.ReadOnlyMigrationFailed or StoreStatus.ReadOnlyDataMissing or StoreStatus.ReadOnlyDataUnreadable;

        public bool IsRecoverable => Status is StoreStatus.ReadOnlyDataMissing or StoreStatus.ReadOnlyDataUnreadable;

        public LoadedState WithDocument(TDoc document) => new(document, Status, LoadedVersion, MigratedFrom, Message, NewerFile, Reason, KeepsSnapshots);

        public LoadedState WithNote(string note, bool keepsSnapshots) => new(Document, Status, LoadedVersion, MigratedFrom, Message + note, NewerFile, Reason, keepsSnapshots);
    }

    // The restore at load needs a snapshot that is in use just now (RestoreAtLoad): Load answers 503 naming it, and the next
    // use tries again.
    [SuppressMessage("Design", "CA1064:Exceptions should be public", Justification = "Never leaves JsonDocumentStore: Load turns it into the 503 of a store that can't be read yet.")]
    [SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "Private; always made with its snapshot.")]
    private sealed class SnapshotUnavailableException(StoreSnapshot snapshot, string reason, IOException inner)
        : Exception("The snapshot " + snapshot.Name + " couldn't be read just now.", inner)
    {
        public StoreSnapshot Snapshot { get; } = snapshot;

        public IOException Inner { get; } = inner;

        // What happened to the file ("The data file was missing and there was no backup").
        public string Reason { get; } = reason;
    }

    // A step of a load that puts the data back failed on disk (moving what couldn't be read aside, writing the copy kept
    // before an upgrade): Load answers the 503 of Message, its user-facing sentence, and logs What; the next use tries again.
    [SuppressMessage("Design", "CA1064:Exceptions should be public", Justification = "Never leaves JsonDocumentStore: Load turns it into a 503.")]
    [SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "Private; always made with what failed.")]
    private sealed class LoadStepFailedException(string what, string message, Exception inner) : Exception(message, inner)
    {
        // What failed, for the log ("it couldn't be moved aside to put its backup or a snapshot in its place").
        public string What { get; } = what;
    }
}
