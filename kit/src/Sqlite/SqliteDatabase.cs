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

/// <summary>
/// A plugin's data in one SQLite file through the server's own Microsoft.Data.Sqlite: the
/// kit's opt-in engine, compiled only with <c>KitUseSqlite=true</c>, for data that needs server-side queries, many small
/// writes or unbounded tables (User Ratings' <c>userratings.db</c>).
/// </summary>
/// <remarks>
/// <para><b>Open</b> (lazily on first use, or eagerly through <see cref="Open"/> from the kit's hosted service). Every
/// connection runs <see cref="OpenPragmas"/>: <c>journal_mode=WAL</c>, <c>synchronous=NORMAL</c>,
/// <c>foreign_keys=ON</c>, <c>busy_timeout=5000</c> (verified in a sandbox on 10.11.5), <c>journal_size_limit</c>
/// (<see cref="JournalSizeLimitBytes"/>) and <c>secure_delete=ON</c> (<see cref="SecureDelete"/>: what a write deletes
/// is overwritten with zeros, so it isn't left in the file's free space for a snapshot's copy to carry), because a
/// pooled connection keeps the state its last user left. A database written by a newer plugin version
/// (<c>user_version</c> above <see cref="CurrentVersion"/>, in the header or, after a crash, still only in the
/// <c>-wal</c>, read through a read-only connection) is opened read-only and never written
/// (<see cref="SqliteDatabaseStatus.ReadOnlyNewerVersion"/>). Otherwise <c>PRAGMA quick_check</c> runs. A line that
/// reports a failure to read (<see cref="SqliteCheckResult.IsInconclusive"/>) makes it
/// <see cref="SqliteDatabaseStatus.Unavailable"/>, tried again at the next use. Damage (a failed check, or
/// <c>SQLITE_CORRUPT</c> (11) or <c>SQLITE_NOTADB</c> (26)) is confirmed after a pause by <c>PRAGMA integrity_check</c>
/// on a fresh read-only connection; only then is the database moved together with its <c>-wal</c> and <c>-shm</c> into
/// <c>quarantine-&lt;yyyyMMdd-HHmmss&gt;/</c> and the newest snapshot that passes <c>PRAGMA integrity_check</c> put in
/// its place, with no sidecars (<see cref="SqliteDatabaseStatus.RestoredFromSnapshot"/>). The same restore runs when
/// the file is missing, or empty, while snapshots of its data exist. When no snapshot passes, nothing is moved and the
/// database stays <see cref="SqliteDatabaseStatus.ReadOnlyCorrupt"/>; starting empty is an admin's choice
/// (<see cref="RecoverAsync(string, bool, CancellationToken)"/>, <see cref="SqliteDatabaseStatus.RecoveredEmpty"/>),
/// and an admin's recovery checks the database in place again first, refusing one that passes (a restart opens it). A
/// step that fails after the move aside puts everything back as it was. Every recovery writes
/// <see cref="RecoveryJournalPath"/> before it moves anything and deletes it once it is done or put back, so a server
/// stopped during one, or a put back that couldn't finish, is put back by the next open before anything else, never a
/// new empty database or a snapshot restored beside the data in its folder. Every incident records the snapshots there
/// are by name in <see cref="KeepSnapshotsMarkerPath"/>, before the copy takes the database's place, kept until one of
/// them is restored (or all of them are gone). A snapshot that can't be read just then (in use, a read error) is "try
/// again later", never a reason to skip it. Then the pending <see cref="SqliteMigration"/> steps run in one transaction
/// after a pre-operation snapshot (<see cref="SnapshotOperations.Migrate"/>); a failure rolls everything back
/// (<see cref="SqliteDatabaseStatus.ReadOnlyMigrationFailed"/>).</para>
/// <para><b>Reads and writes.</b> <see cref="Read{T}"/> uses pooled connections, which stay on as for Jellyfin's own
/// <c>jellyfin.db</c>; <see cref="WriteAsync{T}"/> runs one writer at a time (one <see cref="SemaphoreSlim"/>) in a
/// <c>BEGIN IMMEDIATE</c> transaction. <c>SQLITE_CORRUPT</c> or <c>SQLITE_NOTADB</c> on either makes the database
/// read-only with a banner (<see cref="SqliteDatabaseStatus.ReadOnlyCorrupt"/>) until it is restored; reads go on through
/// read-only connections, and one read-only connection stays open, so no connection of ours that closes later (the pool
/// closes idle ones after a few minutes) checkpoints the WAL into the damaged file.</para>
/// <para><b>Snapshots</b> (<see cref="SnapshotAsync"/>, <see cref="PreOpSnapshotAsync(string, CancellationToken)"/>):
/// <c>BackupDatabase</c> into a temporary file through an unpooled connection, then <c>PRAGMA journal_mode=DELETE</c>
/// on it (a backup of a WAL database is a WAL file, which a read-only check leaves <c>-wal</c> and <c>-shm</c> beside),
/// then <c>PRAGMA integrity_check</c> read-only and unpooled; only a snapshot that passes gets its name, so a damaged
/// live database never rotates the good snapshots out. The daily class keeps <c>SnapshotsToKeep</c>, the pre-operation
/// class the newest five, each rotated on its own, a snapshot's sidecars with it.</para>
/// <para><b>Pools</b>. Before anything moves, copies or replaces the database file, this database's pools are
/// cleared with <c>SqliteConnection.ClearPool</c>, never <c>ClearAllPools</c>, which would also close Jellyfin's pooled
/// <c>jellyfin.db</c> connections in the same process; <see cref="Release"/> and <see cref="Dispose"/> do the same at
/// shutdown, which checkpoints the WAL and frees the file. Snapshot, verify, migration and restore connections are
/// unpooled.</para>
/// <para><b>Isolation</b>. The constructor and every member without a SQLite type in its signature touch no
/// Microsoft.Data.Sqlite type: SQLite work sits in <see cref="MethodImplOptions.NoInlining"/> methods called inside a
/// catch, so a build that can't bind the server's Microsoft.Data.Sqlite makes the database
/// <see cref="SqliteDatabaseStatus.Unavailable"/> with one Error instead of stopping the server.</para>
/// <para>Time stamps in file names are UTC. Plugins create the database with a logger from
/// <c>KitOptions.CreateLogger(factory, "Storage")</c>, normally through <c>AddKitSqliteDatabase</c>.</para>
/// </remarks>
internal sealed partial class SqliteDatabase : IDisposable
{
    /// <summary>The extension of the database and its snapshots.</summary>
    public const string Extension = ".db";

    /// <summary>The name prefix of the quarantine folders next to the database.</summary>
    public const string QuarantinePrefix = "quarantine-";

    /// <summary>The suffix of <see cref="KeepSnapshotsMarkerPath"/>, as for the JSON store.</summary>
    public const string KeepSnapshotsMarkerSuffix = KeepSnapshotsMarker.Suffix;

    /// <summary>The suffix of <see cref="LastRestoreMarkerPath"/>.</summary>
    public const string LastRestoreMarkerSuffix = ".last-restore";

    /// <summary>The suffix of <see cref="DamageMarkerPath"/>.</summary>
    public const string DamageMarkerSuffix = ".damaged";

    /// <summary>The name of the note a quarantine folder holds about why the database was moved there.</summary>
    public const string QuarantineNoteName = "reason.txt";

    /// <summary>The suffix of <see cref="RecoveryJournalPath"/>.</summary>
    public const string RecoveryJournalSuffix = SqliteRecoveryJournal.Suffix;

    /// <summary>
    /// How large, in bytes, the <c>-wal</c> file may stay after a checkpoint has reset it (<c>PRAGMA
    /// journal_size_limit</c>, 4 MiB). Without a limit SQLite reuses the file at the size of the largest batch written
    /// between two checkpoints and doesn't shrink it while a connection is open, so after one large import the WAL
    /// could stay many times the size of the database beside it; with it the file is cut to at most this once a
    /// checkpoint resets it, while the everyday writes of a few rows stay far below it.
    /// </summary>
    public const long JournalSizeLimitBytes = 4L * 1024 * 1024;

    /// <summary>The pragmas run on every open of a writable connection (read back in a sandbox).</summary>
    public const string OpenPragmas = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA journal_size_limit=4194304; PRAGMA secure_delete=ON;";

    /// <summary>The pragmas of a writable connection of a database that opted out of <see cref="SecureDelete"/>.</summary>
    public const string OpenPragmasWithoutSecureDelete = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA journal_size_limit=4194304; PRAGMA secure_delete=OFF;";

    /// <summary>
    /// The problem code of the 409 an admin's data operation answers while the database is damaged
    /// (<see cref="SqliteDatabaseStatus.ReadOnlyCorrupt"/>), also when the operation's own check is what found it: a
    /// page then offers the damaged database's restore or Start empty.
    /// </summary>
    public const string DamagedCode = "Damaged";

    /// <summary>The pragmas of a read-only connection, which can't change the journal mode.</summary>
    public const string ReadOnlyPragmas = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";

    /// <summary>
    /// How long, in seconds, a command waits for a lock another connection holds before the database answers 503 with
    /// <see cref="SqliteMessages.Busy"/> (a database locked or busy longer than 5 s answers 503). Every connection
    /// string sets it as Microsoft.Data.Sqlite's <c>DefaultTimeout</c>: SQLite's own busy handler waits
    /// <c>busy_timeout</c> (5000 ms) and Microsoft.Data.Sqlite then retries until the command timeout, whose default of
    /// 30 s made a locked database a raw "database is locked" 500 after about 34 s, with the writer lock held all
    /// along.
    /// </summary>
    public const int CommandTimeoutSeconds = 5;

    // SQLite's primary result codes the database reacts to.
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SqliteIoErr = 10;
    private const int SqliteCorrupt = 11;
    private const int SqliteFull = 13;
    private const int SqliteNotADatabase = 26;

    // Why a snapshot was passed over without reading it (the JSON store's wording).
    private const string NoPermission = "no permission to read it";

    private const int CheckLines = 20;
    private const string TimestampFormat = "yyyyMMdd-HHmmss";
    private const string TempSuffix = ".tmp";
    private const string RestoreTempSuffix = ".restore.tmp";

    // The copy an admin's recovery checks the database in place on first (ThrowIfReadableDatabaseInPlace).
    private const string RecheckSuffix = ".recheck.tmp";

    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long after a failed open the next use tries again; uses in between get the 503 at once.</summary>
    public static readonly TimeSpan OpenRetryInterval = TimeSpan.FromSeconds(5);

    private readonly IReadOnlyList<SqliteMigration> _migrations;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _snapshotLock = new(1, 1);

    // Readers and writers hold it shared while they use a connection; a restore holds it alone while the file is moved or
    // replaced, so no connection of ours keeps the file open then. Taken and released synchronously, on one thread.
    private readonly ReaderWriterLockSlim _gate = new(LockRecursionPolicy.SupportsRecursion);
    private readonly Lock _openLock = new();
    private readonly Lock _guardLock = new();

    // The requested checkpoints' lock, and the stop of a round running when the database is disposed.
    private readonly Lock _checkpointLock = new();
    private readonly CancellationTokenSource _checkpointStop = new();
    private readonly CancellationToken _checkpointStopToken;

    private volatile OpenState? _state;

    // While the database is ReadOnlyCorrupt: one read-only, unpooled connection held open, so that no connection of
    // ours that closes later is the last one, which would checkpoint the WAL into the damaged file (a SqliteConnection,
    // kept as IDisposable: no field names a SQLite type, see Isolation above).
    private IDisposable? _corruptGuard;
    private volatile SqliteCheckResult? _lastQuickCheck;
    private volatile SqliteRecoveryResult? _lastRecovery;
    private volatile SqliteReindexResult? _lastReindex;
    private volatile string? _lastOpenError;

    // The 503's sentence while the open is tried again later: a snapshot's name when one couldn't be read just then.
    private volatile string? _unavailableMessage;

    // The quarantine folder of a recovery that didn't finish, whose files wait there while a readable database put back
    // by hand is used as it is (its journal kept), as the last open found it; Notice names it while the folder is
    // there. LogFilesOnly: the folder holds the damaged database's -wal or -shm without the database, which are never
    // moved back beside the one in place (SQLite would replay them into it).
    private volatile KeptAsideFolder? _keptAside;

    // The .keep-snapshots marker: the snapshots there were at the last incident (a restore at open, an admin's
    // recovery, a start empty), by name, never rotated out, across restarts, until one of them is restored (as the JSON
    // store keeps them). Null when there is none.
    private volatile KeptSnapshots<SqliteDatabaseStatus>? _kept;

    // The snapshot whose "couldn't be read just now" was last logged at Warning: the next attempts on it log at Debug.
    private string? _snapshotInUseLogged;
    private string? _pooledConnectionString;
    private string? _readOnlyConnectionString;
    private string? _unpooledConnectionString;
    private long _generation;
    private long _restores;
    private long _lastSnapshotTicks;
    private bool _openFailureLogged;
    private long _nextOpenAttemptTicks;
    private int _journalModeWarned;

    // 1 once the kept snapshots were named in a Warning in this process (the JSON store's WarnOfKeptSnapshots), 0 again
    // when an incident records new ones or they are released.
    private int _keptSnapshotsLogged;
    private volatile bool _disposed;

    // The checkpoints (RequestCheckpoint), under _checkpointLock (above): the requests counted, the latest request a
    // complete checkpoint covered, the round running now (null when none runs) and what Diagnostics shows.
    private long _checkpointRequested;
    private long _checkpointCompleted;
    private TaskCompletionSource<bool>? _checkpointRound;
    private DateTime? _lastCheckpointUtc;
    private DateTime? _lastCheckpointTryUtc;
    private string? _lastCheckpointOutcome;
    private int _checkpointRoundsFailed;

    // Whether the last open found frames in the -wal before its first connection (OpenCore; EnsureOpen asks for a
    // checkpoint then).
    private bool _walFramesAtOpen;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteDatabase"/> class. Nothing is opened, and no SQLite type is
    /// touched, until the database is first used.
    /// </summary>
    /// <param name="file">The database file, for example <c>&lt;data&gt;/userratings/userratings.db</c>. Created on first use.</param>
    /// <param name="migrations">The schema steps, one for each version from 1 to the current one.</param>
    /// <param name="logger">The logger (category <c>Jellyfin.Plugin.&lt;X&gt;.Kit.Storage</c>).</param>
    /// <param name="snapshotDirectory">The snapshot folder; <c>snapshots</c> next to the file by default.</param>
    /// <param name="timeProvider">The clock for file and folder time stamps; the system clock by default.</param>
    public SqliteDatabase(
        string file,
        IReadOnlyList<SqliteMigration> migrations,
        ILogger logger,
        string? snapshotDirectory = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(file);
        ArgumentNullException.ThrowIfNull(migrations);
        ArgumentNullException.ThrowIfNull(logger);

        var ordered = migrations.OrderBy(m => m?.Version ?? 0).ToList();
        if (ordered.Count == 0)
        {
            throw new ArgumentException("A SQLite database needs at least the migration that creates its schema (version 1).", nameof(migrations));
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(ordered[i], nameof(migrations));
            ordered[i].Validate();
            if (ordered[i].Version != i + 1)
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"The SQLite migrations must be versions 1 to {ordered.Count}, each once; version {i + 1} is missing or repeated."),
                    nameof(migrations));
            }
        }

        _migrations = ordered;
        FilePath = Path.GetFullPath(file);
        Folder = Path.GetDirectoryName(FilePath)!;
        StoreName = Path.GetFileNameWithoutExtension(FilePath);
        SnapshotDirectory = Path.GetFullPath(snapshotDirectory ?? Path.Combine(Folder, KitPaths.SnapshotsFolder));
        CurrentVersion = ordered[^1].Version;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _checkpointStopToken = _checkpointStop.Token;
    }

    // What one try of a requested checkpoint found (TryCheckpoint).
    private enum CheckpointOutcome
    {
        Complete,
        Readers,
        Writer,
        ReadOnly,
        Stopped,
        Failed
    }

    // What a snapshot's copy for a restore turned out to be (PrepareRestoreCopy).
    private enum RestoreCopy
    {
        Ready,
        Unusable,
        Unreadable
    }

    /// <summary>
    /// Gets how long the open waits before it checks a database that failed its <c>quick_check</c> a second time
    /// (with <c>PRAGMA integrity_check</c>, on a fresh read-only connection), before anything is moved. Tests shorten it.
    /// </summary>
    internal TimeSpan DamageRecheckDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets how long pre-operation snapshots are kept, by age instead of the newest
    /// <see cref="SnapshotOperations.ToKeep"/> (opt-in, the <c>preOpKeepWithin</c> of <c>AddKitSqliteDatabase</c>):
    /// every one taken within this time, up to <see cref="SnapshotOperations.MaxKeptByAge"/>, and none older (no newest
    /// five kept besides), rotated when one is taken and at every daily snapshot (<see cref="SnapshotAsync"/>), with
    /// the copies of <see cref="PreOpCopies"/>. Null keeps the newest five.
    /// </summary>
    public TimeSpan? PreOpKeepWithin { get; init; }

    /// <summary>
    /// Gets the files whose pre-operation copies, in the same <c>pre-op</c> folder, the daily snapshot rotates by
    /// <see cref="PreOpKeepWithin"/> too: file names such as <c>userratings-archived.jsonl</c>, whose copies are
    /// <c>userratings-archived-&lt;operation&gt;-&lt;yyyyMMdd-HHmmss&gt;.jsonl</c> (the kit's archive's). None by
    /// default.
    /// </summary>
    public IReadOnlyList<string> PreOpCopies { get; init; } = [];

    /// <summary>
    /// Gets a value indicating whether deleted content is overwritten with zeros (<c>PRAGMA secure_delete=ON</c> on
    /// every writable connection; on by default). Without it SQLite leaves a deleted row's bytes in the page's free
    /// space and in free pages, where they stay in the file, and in every snapshot's copy of it (<c>BackupDatabase</c>
    /// copies pages as they are), until the space is reused. A database whose deletes carry nothing private, and that
    /// writes a lot, may turn it off (the <c>secureDelete</c> of <c>AddKitSqliteDatabase</c>).
    /// </summary>
    public bool SecureDelete { get; init; } = true;

    /// <summary>
    /// Gets how long a requested checkpoint waits before its first try (<see cref="RequestCheckpoint"/>), so the requests of a
    /// burst of writes become one checkpoint. Tests shorten it.
    /// </summary>
    internal TimeSpan CheckpointDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Gets the waits between the tries of a requested checkpoint that another connection's read (or a write) kept from
    /// finishing; after the last one the checkpoint stays pending, logged at Warning, until a later write or the daily
    /// maintenance tries again. About two minutes in all by default. Tests shorten them.
    /// </summary>
    internal IReadOnlyList<TimeSpan> CheckpointRetryDelays { get; init; } =
        [.. new[] { 0.5, 1, 2, 4, 8, 15, 30, 30, 30 }.Select(TimeSpan.FromSeconds)];

    /// <summary>
    /// Gets a value indicating whether a requested checkpoint hasn't completed yet (<see cref="RequestCheckpoint"/>): one is
    /// waiting or trying now, or its tries ran out and it waits for a later write or the daily maintenance.
    /// </summary>
    public bool CheckpointPending
    {
        get
        {
            lock (_checkpointLock)
            {
                return _checkpointCompleted < _checkpointRequested;
            }
        }
    }

    /// <summary>
    /// Gets what tests make a recovery's later step fail with: called with <c>install</c> before the checked snapshot's
    /// copy is renamed into place of the database moved aside (at each of the three tries), and with <c>open</c> before what
    /// took its place is opened again; whatever it throws is that step's failure. It is also called with <c>confirm</c>
    /// between the open's failed quick_check and the pause before its second check, where tests change the file the second
    /// check reads. <c>null</c> outside tests.
    /// </summary>
    internal Action<string>? RecoveryStepFault { get; init; }

    /// <summary>
    /// Gets what tests make a <c>VACUUM</c> fail with (<see cref="SqliteMigration.VacuumAfter"/>, and its retry at a later
    /// open): called before each <c>VACUUM</c>; whatever it throws is that <c>VACUUM</c>'s failure. <c>null</c> outside tests.
    /// </summary>
    internal Action? VacuumFault { get; init; }

    /// <summary>
    /// Gets what tests run inside a requested checkpoint's try, to interleave with it: called with <c>locked</c> while the
    /// try holds the writer lock, before it checkpoints, and with <c>tried</c> after the try let the lock go, before its
    /// outcome is counted. <c>null</c> outside tests.
    /// </summary>
    internal Action<string>? CheckpointTryHook { get; init; }

    /// <summary>
    /// Gets the marker of a <see cref="SqliteMigration.VacuumAfter"/> step whose <c>VACUUM</c> hasn't succeeded yet:
    /// <c>&lt;file&gt;.vacuum-pending</c> beside the database, written before the <c>VACUUM</c> and deleted once one
    /// succeeds, so a failed one (a full disk: it needs room for a copy) is tried again at each later open.
    /// </summary>
    public string VacuumPendingPath => FilePath + ".vacuum-pending";

    /// <summary>
    /// Gets the full path of the database file.
    /// </summary>
    public string FilePath { get; }

    /// <summary>
    /// Gets the folder that holds the database, its sidecars and its quarantine folders.
    /// </summary>
    public string Folder { get; }

    /// <summary>
    /// Gets the database's name, the file name without extension (<c>userratings</c>); snapshots are named after it.
    /// </summary>
    public string StoreName { get; }

    /// <summary>
    /// Gets the snapshot folder; the pre-operation snapshots are in its <c>pre-op</c> sub-folder.
    /// </summary>
    public string SnapshotDirectory { get; }

    /// <summary>
    /// Gets the schema version (<c>PRAGMA user_version</c>) this build reads and writes: the last migration's.
    /// </summary>
    public int CurrentVersion { get; }

    /// <summary>
    /// Gets the marker file that keeps the snapshots, daily and pre-operation, there were at the last incident:
    /// <c>&lt;file&gt;.keep-snapshots</c>, the JSON store's format and code (<see cref="KeepSnapshotsMarker"/>). Every
    /// incident (a restore at open, an admin's recovery, a start empty) records the snapshots there are then by name,
    /// so rotation keeps exactly those, whatever the clock or their names' dates; an admin's
    /// <see cref="RestoreSnapshotAsync"/> of one of them releases them, and one taken since never does (as for the JSON
    /// store: with the clock behind the newest snapshots at the incident, every snapshot taken afterwards was dated
    /// before the time the marker held, counted as kept and, restored, released the kept ones). A development build's
    /// marker of the time alone is read as it meant and recorded by name once.
    /// </summary>
    public string KeepSnapshotsMarkerPath => FilePath + KeepSnapshotsMarkerSuffix;

    /// <summary>
    /// Gets the marker of the last restore, <c>&lt;file&gt;.last-restore</c>: the snapshot that became the data and when.
    /// A corruption restore prefers the snapshots taken after it, then that snapshot, before any older one: the
    /// pre-operation snapshot <c>restore</c> taken just before holds the state an admin chose to replace, so it is newer
    /// than the restored data without being its history.
    /// </summary>
    public string LastRestoreMarkerPath => FilePath + LastRestoreMarkerSuffix;

    /// <summary>
    /// Gets the marker a damage found at run time leaves (<c>&lt;file&gt;.damaged</c>): damage <c>quick_check</c>
    /// doesn't see (an index whose entries don't match its table, found by the <c>integrity_check</c> before a
    /// pre-operation snapshot) is found again after a restart. The open then runs <c>integrity_check</c>: a database
    /// that passes is opened, one whose indexes only are damaged has them rebuilt (<see cref="LastReindex"/>), any
    /// other is restored from the newest good snapshot. The marker goes once the database passes, or a snapshot took
    /// its place.
    /// </summary>
    public string DamageMarkerPath => FilePath + DamageMarkerSuffix;

    /// <summary>
    /// Gets the journal of a recovery under way, <c>&lt;file&gt;.recovery</c> (<see cref="SqliteRecoveryJournal"/>):
    /// written and flushed before a recovery moves anything, deleted once it is done or what it moved is back. The open
    /// finds it after the server stopped or was killed during a recovery, or after a put back that couldn't finish, and
    /// puts back what it names first.
    /// </summary>
    public string RecoveryJournalPath => FilePath + RecoveryJournalSuffix;

    /// <summary>
    /// Gets how the database came up, or what was found since (<see cref="SqliteDatabaseStatus.ReadOnlyCorrupt"/>). Opens
    /// it on first use; <see cref="SqliteDatabaseStatus.Unavailable"/> when that fails.
    /// </summary>
    public SqliteDatabaseStatus Status => TryEnsureOpen()?.Status ?? SqliteDatabaseStatus.Unavailable;

    /// <summary>
    /// Gets a value indicating whether the database refuses every write and snapshot: it comes from a newer plugin
    /// version, its upgrade failed, it is damaged, or it can't be opened. Background writers check it and stay idle.
    /// </summary>
    public bool IsReadOnly => TryEnsureOpen() is not { } state || IsReadOnlyStatus(state.Status);

    /// <summary>
    /// Gets one sentence about the status for the settings page's banner and Diagnostics, or <c>null</c> when it is
    /// <see cref="SqliteDatabaseStatus.Ok"/>.
    /// </summary>
    public string? StatusMessage => TryEnsureOpen() is { } state ? state.Message : UnavailableMessage;

    /// <summary>
    /// Gets one sentence for an admin about something to deal with while the database works, for the settings page's
    /// banner and Diagnostics, or <c>null</c>: a recovery that didn't finish has its files in a quarantine folder,
    /// named here, while a readable database put back by hand is used as it is
    /// (<see cref="SqliteMessages.KeptAside"/>). It stays, at every open, until that folder is deleted or moved.
    /// </summary>
    public string? Notice
    {
        get
        {
            TryEnsureOpen();
            var kept = _keptAside;
            if (kept is null)
            {
                return null;
            }

            var message = kept.LogFilesOnly ? SqliteMessages.KeptAsideLogFiles(kept.Folder) : SqliteMessages.KeptAside(kept.Folder);
            try
            {
                return Directory.Exists(Path.Combine(Folder, kept.Folder)) ? message : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return message;
            }
        }
    }

    /// <summary>
    /// Gets the schema version the database had when it was opened (or restored), or <c>null</c> when it was created.
    /// </summary>
    public int? LoadedVersion => TryEnsureOpen()?.LoadedVersion;

    /// <summary>
    /// Gets the schema version the database is at now: <see cref="CurrentVersion"/>, unless it is read-only.
    /// </summary>
    public int? SchemaVersion => TryEnsureOpen()?.SchemaVersion;

    /// <summary>
    /// Gets the schema version the database was upgraded from when it was opened, or <c>null</c> when no upgrade ran.
    /// </summary>
    public int? MigratedFrom => TryEnsureOpen()?.MigratedFrom;

    /// <summary>
    /// Gets a counter that every committed write, restore and recovery raises (<c>Generation</c>), so a cache can
    /// tell whether the data changed since it filled.
    /// </summary>
    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>
    /// Gets a counter that only a restore raises: an admin's snapshot restore, a corruption restore (or a start empty)
    /// while the server runs, and the restore at open. While the server runs it moves once the
    /// file is replaced, just before <see cref="Generation"/> moves for the same restore. A cache that drops its entries one
    /// write at a time compares it on every read and starts over when it moved (its entries hold the state from before the
    /// data was replaced, and no write named them), and discards a fill whose query began before it moved.
    /// </summary>
    public long RestoreCount => Interlocked.Read(ref _restores);

    /// <summary>
    /// Gets the last <c>PRAGMA quick_check</c> in this process, or <c>null</c>.
    /// </summary>
    public SqliteCheckResult? LastQuickCheck => _lastQuickCheck;

    /// <summary>
    /// Gets the last corruption restore in this process, or <c>null</c>.
    /// </summary>
    public SqliteRecoveryResult? LastRecovery => _lastRecovery;

    /// <summary>
    /// Gets the last rebuild of the indexes at open in this process (<see cref="DamageMarkerPath"/>), or <c>null</c>.
    /// </summary>
    public SqliteReindexResult? LastReindex => _lastReindex;

    /// <summary>
    /// Gets when <see cref="SnapshotAsync"/> last wrote a snapshot in this process (UTC), or <c>null</c>.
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
    /// Gets the time recorded with the kept snapshots (<see cref="KeepSnapshotsMarkerPath"/>), while there are any: the later
    /// of the last incident (a restore at open, an admin's recovery, a start empty) and the newest kept snapshot's time plus
    /// a second, never moved back, so it is later than every kept snapshot; <c>null</c> when nothing is kept (no incident, no
    /// snapshot then, or an admin has restored one of them since). Which snapshots are kept goes by their names, not by this
    /// time: one taken since, while the clock was behind, is dated before it and still rotates.
    /// </summary>
    public DateTime? KeepSnapshotsBeforeUtc
    {
        get
        {
            TryEnsureOpen();
            return _kept?.BeforeUtc;
        }
    }

    /// <summary>
    /// Gets how the data was found when the kept snapshots were recorded: <see cref="SqliteDatabaseStatus.RestoredFromSnapshot"/>
    /// or <see cref="SqliteDatabaseStatus.RecoveredEmpty"/>; <c>null</c> when nothing is kept, or the marker was written
    /// before it said.
    /// </summary>
    public SqliteDatabaseStatus? KeptSnapshotsIncident
    {
        get
        {
            TryEnsureOpen();
            return _kept?.Incident;
        }
    }

    // The 503's sentence while the database can't be opened: the snapshot's name when a restore waits for one that
    // couldn't be read just then, else the general one. Path-free, as every message a client sees.
    private string UnavailableMessage => _unavailableMessage ?? SqliteMessages.Unavailable;

    // The pragmas of this database's writable connections (SecureDelete).
    private string WritablePragmas => SecureDelete ? OpenPragmas : OpenPragmasWithoutSecureDelete;

    /// <summary>
    /// Opens the database now, if it isn't open yet: the integrity check, a corruption restore, the upgrade. Never
    /// throws; the kit's hosted service calls it once the server has started.
    /// </summary>
    /// <returns>The status.</returns>
    public SqliteDatabaseStatus Open() => Status;

    /// <summary>
    /// Throws the 503 every <see cref="WriteAsync{T}"/> throws while the database is read-only, and does nothing while it
    /// is writable. For a request's write that looks something up before it changes anything.
    /// </summary>
    /// <exception cref="PluginException">503: the database is read-only or can't be opened.</exception>
    public void ThrowIfReadOnly() => ThrowIfReadOnly(EnsureOpen());

    /// <summary>
    /// Runs a read on a pooled connection. Several statements see one state of the data only inside a transaction the
    /// read begins itself (<c>connection.BeginTransaction(deferred: true)</c>, each command given it).
    /// </summary>
    /// <typeparam name="T">The result.</typeparam>
    /// <param name="read">The read; it must not keep the connection.</param>
    /// <returns>Its result.</returns>
    /// <exception cref="PluginException">503: the database can't be opened, its upgrade failed, its file is missing, the
    /// read found it damaged (it is read-only from then on), a read failed on disk, or another connection kept the
    /// database locked for more than <see cref="CommandTimeoutSeconds"/> (<see cref="SqliteMessages.Busy"/>).</exception>
    public T Read<T>(Func<SqliteConnection, T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var state = EnsureOpen();
        if (state.Status == SqliteDatabaseStatus.ReadOnlyMigrationFailed)
        {
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.MigrationFailed);
        }

        if (state.Missing)
        {
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.Missing);
        }

        EnterShared();
        try
        {
            HoldCorruptGuardIfDamaged();
            using var connection = OpenForRead(state);
            return read(connection);
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            MarkCorrupt(DescribeSqliteError(ex), ex);
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.Corrupt, ex);
        }
        catch (SqliteException ex) when (IsBusy(ex))
        {
            throw Busy(ex, "read");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteIoErr)
        {
            // A read error says nothing about the data (a lock another program holds, a network drive): nothing is marked.
            _logger.LogWarning(ex, "A read of {File} failed on disk; nothing was changed", FilePath);
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.ReadFailed, ex);
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    /// <summary>
    /// Runs a write: one at a time, in a <c>BEGIN IMMEDIATE</c> transaction that commits when the write returns and
    /// rolls back when it throws. Every command must be given the transaction. The wait for this database's writer lock
    /// (the writes before it in this process) has the same budget as a lock another connection holds: what is left of
    /// <see cref="CommandTimeoutSeconds"/> since the call began, then 503 <see cref="SqliteMessages.Busy"/>. So while
    /// the database is busy, writes queued behind one another answer within about 5 s each, not 5, 11, 16 … s one after
    /// another, and one member's queue never holds up everyone else's answer.
    /// </summary>
    /// <typeparam name="T">The result.</typeparam>
    /// <param name="write">The write; synchronous, it must not keep the connection or the transaction.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer lock; a started write always finishes.</param>
    /// <returns>Its result.</returns>
    /// <exception cref="PluginException">503: the database is read-only, can't be opened, is damaged (found now), the
    /// disk is full, another connection kept it locked for more than <see cref="CommandTimeoutSeconds"/>, or the writes
    /// before this one kept the writer lock that long (<see cref="SqliteMessages.Busy"/>; the writer lock is released
    /// then, the write rolled back or never begun).</exception>
    public Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, T> write, CancellationToken cancellationToken)
        => RunWriteAsync(write, commit: true, cancellationToken);

    /// <summary>
    /// Runs a write as <see cref="WriteAsync{T}"/> does,
    /// or, with <paramref name="commit"/> false, runs it and rolls it back: an import's dry run is the real import undone.
    /// </summary>
    /// <typeparam name="T">The result.</typeparam>
    /// <param name="write">The write.</param>
    /// <param name="commit">Whether the transaction commits.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer lock.</param>
    /// <returns>Its result.</returns>
    internal async Task<T> RunWriteAsync<T>(Func<SqliteConnection, SqliteTransaction, T> write, bool commit, CancellationToken cancellationToken)
        => (await RunWriteAsync(write, commit, preOpOperation: null, cancellationToken).ConfigureAwait(false)).Result;

    /// <summary>
    /// Runs a write as
    /// <see cref="RunWriteAsync{T}(Func{SqliteConnection, SqliteTransaction, T}, bool, CancellationToken)"/> does,
    /// after a pre-operation snapshot taken in the same hold of the writer lock: the snapshot then holds exactly the
    /// state the write replaces, and no other write can commit in between and be in neither. Lock order: the writer
    /// lock, then the snapshot lock.
    /// </summary>
    /// <typeparam name="T">The result.</typeparam>
    /// <param name="write">The write.</param>
    /// <param name="commit">Whether the transaction commits.</param>
    /// <param name="preOpOperation">One of <see cref="SnapshotOperations.All"/>, or <c>null</c> for no snapshot.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer and snapshot locks.</param>
    /// <returns>Its result and the snapshot's path (<c>null</c> when none was asked for or it couldn't be written).</returns>
    internal Task<(T Result, string? Safety)> RunWriteAsync<T>(Func<SqliteConnection, SqliteTransaction, T> write, bool commit, string? preOpOperation, CancellationToken cancellationToken)
        => RunWriteAsync(write, commit, preOpOperation, check: null, cancellationToken);

    /// <summary>
    /// Runs a write as
    /// <see cref="RunWriteAsync{T}(Func{SqliteConnection, SqliteTransaction, T}, bool, string, CancellationToken)"/>
    /// does, with <paramref name="check"/> run first, before the pre-operation snapshot, in a transaction of its own
    /// that is always rolled back, in the same hold of the writer lock: a check that throws (an import whose plan
    /// changed since its dry run) writes nothing and leaves no snapshot (so a refused import adds no <c>import</c>
    /// snapshot to the rotation for a write that never happened). The check sees exactly the state the write
    /// will, since no other write can commit in between. It runs only when a snapshot is asked for (without one, the
    /// write's own check refuses it, rolled back), and a check that does the write's work holds the writer lock for it
    /// twice.
    /// </summary>
    /// <typeparam name="T">The result.</typeparam>
    /// <param name="write">The write.</param>
    /// <param name="commit">Whether the transaction commits.</param>
    /// <param name="preOpOperation">One of <see cref="SnapshotOperations.All"/>, or <c>null</c> for no snapshot.</param>
    /// <param name="check">Runs before the snapshot and throws to refuse the write; <c>null</c> for none.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer and snapshot locks.</param>
    /// <returns>Its result and the snapshot's path (<c>null</c> when none was asked for or it couldn't be written).</returns>
    internal async Task<(T Result, string? Safety)> RunWriteAsync<T>(Func<SqliteConnection, SqliteTransaction, T> write, bool commit, string? preOpOperation, Action<SqliteConnection, SqliteTransaction>? check, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var begun = Stopwatch.GetTimestamp();
        ThrowIfReadOnly(EnsureOpen());
        await WaitForWriterAsync(begun, cancellationToken).ConfigureAwait(false);
        (T Result, string? Safety) outcome;
        try
        {
            ThrowIfReadOnly(EnsureOpen());
            string? safety = null;
            if (preOpOperation is not null)
            {
                if (check is not null)
                {
                    WriteCore(
                        (connection, transaction) =>
                        {
                            check(connection, transaction);
                            return 0;
                        },
                        commit: false);
                }

                safety = await PreOpSnapshotAsync(preOpOperation, spare: null, cancellationToken).ConfigureAwait(false);

                // The snapshot's check may have found the live database damaged.
                ThrowIfReadOnly(EnsureOpen());
            }

            var result = WriteCore(write, commit);
            if (commit)
            {
                Interlocked.Increment(ref _generation);
            }

            outcome = (result, safety);
        }
        finally
        {
            _writeLock.Release();
        }

        // A checkpoint whose tries ran out is tried again after a later write.
        if (commit)
        {
            RetryPendingCheckpoint();
        }

        return outcome;
    }

    /// <summary>
    /// Runs <c>PRAGMA quick_check</c> (at the start of the daily maintenance). A failure makes the database read-only
    /// with the integrity banner until it is restored.
    /// </summary>
    /// <returns>The result; <c>null</c> when the database can't be opened.</returns>
    public SqliteCheckResult? QuickCheck()
    {
        if (TryEnsureOpen() is not { } state)
        {
            return null;
        }

        try
        {
            return QuickCheckCore(state);
        }
        catch (Exception ex) when (IsBindingFailure(ex))
        {
            NoteBindingFailure(ex);
            return null;
        }
    }

    /// <summary>
    /// Asks for a <c>PRAGMA wal_checkpoint(TRUNCATE)</c> and returns at once (the checkpoint never runs on the
    /// caller's thread): every frame of the <c>-wal</c> goes into the database file and the <c>-wal</c> is
    /// cut to zero bytes, so the earlier versions of the pages a write changed (a deleted row's, which the <c>-wal</c>
    /// keeps until it is reset) leave it soon rather than at the next automatic checkpoint. A plugin asks for it after
    /// the commit of a deletion that must not linger.
    /// </summary>
    /// <remarks>
    /// <para>The checkpoint runs in the background: after <see cref="CheckpointDelay"/> (the requests of a burst become one),
    /// on a connection with no busy wait, holding this database's writer lock only while it runs and never while it waits:
    /// another connection reading an older snapshot makes it stop at once, incomplete, and it is tried again after each of
    /// <see cref="CheckpointRetryDelays"/> (a write that wants the writer lock meanwhile gets it at once, instead of
    /// waiting behind a 5 s busy wait and answering 503). When the tries run out it is
    /// logged at Warning and stays pending (<see cref="CheckpointPending"/>, Diagnostics' <c>Checkpoint</c>): the next write
    /// to commit and the daily maintenance's <c>Checkpoint</c> step try again. Nothing is done while the database is
    /// read-only, so a damaged file is never written; the request stays pending.</para>
    /// </remarks>
    /// <returns>A task that completes when a checkpoint covering this request completed (<c>true</c>), or when its tries
    /// ran out or the database is read-only or stopping (<c>false</c>, still pending). It never fails.</returns>
    public Task<bool> RequestCheckpoint()
    {
        lock (_checkpointLock)
        {
            if (_disposed)
            {
                return Task.FromResult(false);
            }

            _checkpointRequested++;
            return StartCheckpointRoundLocked();
        }
    }

    /// <summary>
    /// Waits for the checkpoints asked for so far, without asking for one: the round running now, if any.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns><c>true</c> when none is pending (at once when none was asked for), <c>false</c> when the round running now
    /// ended with one pending, or one is pending and no round runs.</returns>
    public Task<bool> WaitForCheckpointAsync(CancellationToken cancellationToken)
    {
        lock (_checkpointLock)
        {
            return _checkpointRound is { } round
                ? round.Task.WaitAsync(cancellationToken)
                : Task.FromResult(_checkpointCompleted >= _checkpointRequested);
        }
    }

    /// <summary>
    /// Asks for a checkpoint (<see cref="RequestCheckpoint"/>) and waits for its outcome: the daily maintenance's
    /// <c>Checkpoint</c> step, the backstop of every checkpoint asked for since. Never for a request's thread, which asks
    /// with <see cref="RequestCheckpoint"/> and goes on.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait (the checkpoint itself goes on).</param>
    /// <returns>Whether the <c>-wal</c> was checkpointed in full and cut.</returns>
    /// <exception cref="OperationCanceledException">The wait was cancelled.</exception>
    public Task<bool> CheckpointAsync(CancellationToken cancellationToken) => RequestCheckpoint().WaitAsync(cancellationToken);

    /// <summary>
    /// Writes a daily snapshot, <c>&lt;snapshots&gt;/&lt;store&gt;-&lt;yyyyMMdd-HHmmss&gt;.db</c>, checked with
    /// <c>PRAGMA integrity_check</c> before it gets its name, and deletes the oldest daily snapshots, keeping
    /// <paramref name="keep"/>. With <see cref="PreOpKeepWithin"/> set it also deletes the pre-operation snapshots, and
    /// the copies of <see cref="PreOpCopies"/>, older than that (so they don't wait for the next pre-operation snapshot,
    /// which may never come). Does nothing while the database is read-only (or damaged); writes no snapshot when
    /// <paramref name="keep"/> is 0. A snapshot that fails its check is deleted and logged as an Error, the earlier
    /// ones are kept, and the live database is checked next.
    /// </summary>
    /// <param name="keep">How many daily snapshots to keep (<c>SnapshotsToKeep</c>); 0 disables them.</param>
    /// <param name="cancellationToken">Cancels waiting for another snapshot to finish.</param>
    /// <returns>The new snapshot's path, or <c>null</c> when none was written.</returns>
    public async Task<string?> SnapshotAsync(int keep, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(keep);
        if (!CanSnapshot("daily"))
        {
            return null;
        }

        await _snapshotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var utc = _timeProvider.GetUtcNow().UtcDateTime;
            ExpirePreOp(utc);
            if (keep == 0)
            {
                return null;
            }

            var path = SnapshotRotation.NewPath(SnapshotDirectory, StoreName, Extension, utc);
            if (!WriteSnapshot(path))
            {
                return null;
            }

            var deleted = SnapshotRotation.Rotate(SnapshotDirectory, StoreName, Extension, keep, _logger, nowUtc: utc, companionSuffixes: SqliteFiles.SidecarSuffixes, keepNames: KeptForRotation()?.Names);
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
    /// Takes a pre-operation snapshot before a risky operation (migrations, an import, a restore, a purge, a plugin's
    /// own): <c>&lt;snapshots&gt;/pre-op/&lt;store&gt;-&lt;operation&gt;-&lt;yyyyMMdd-HHmmss&gt;.db</c>, checked as a
    /// daily one, rotated on its own (the newest <see cref="SnapshotOperations.ToKeep"/>), so retries never push the
    /// daily snapshots out. Does nothing while the database is read-only.
    /// </summary>
    /// <param name="operation">One of <see cref="SnapshotOperations.All"/>.</param>
    /// <param name="cancellationToken">Cancels waiting for another snapshot to finish.</param>
    /// <returns>The new snapshot's path, or <c>null</c> when none was written.</returns>
    public Task<string?> PreOpSnapshotAsync(string operation, CancellationToken cancellationToken)
        => PreOpSnapshotAsync(operation, spare: null, cancellationToken);

    /// <summary>
    /// Lists the database's snapshots, daily and pre-operation ones, newest first, for <c>GET
    /// /&lt;Route&gt;/Admin/Snapshots</c>, each one's schema version read from its header.
    /// </summary>
    /// <returns>The snapshots.</returns>
    public IReadOnlyList<StoreSnapshotInfo> ListSnapshots()
    {
        TryEnsureOpen();
        var kept = _kept;
        return SnapshotRotation.List(SnapshotDirectory, StoreName, Extension)
            .Select(s => new StoreSnapshotInfo(s.Name, SnapshotKind.Daily, null, s.Utc, s.Size, SqliteFiles.ReadHeader(s.Path)?.UserVersion, kept?.Keeps(s) == true))
            .Concat(SnapshotRotation.ListPreOp(SnapshotDirectory, StoreName, Extension)
                .Select(s => new StoreSnapshotInfo(s.Name, SnapshotKind.PreOp, s.Operation, s.Utc, s.Size, SqliteFiles.ReadHeader(s.Path)?.UserVersion, kept?.Keeps(s) == true)))
            .OrderByDescending(s => s.Utc)
            .ThenBy(s => s.Kind)
            .ToList();
    }

    /// <summary>
    /// Lists the quarantine folders next to the database, newest first (kept until an admin deletes them).
    /// </summary>
    /// <returns>The folders; none when there are none or the folder can't be listed.</returns>
    public IReadOnlyList<SqliteQuarantineInfo> ListQuarantines()
    {
        var found = new List<SqliteQuarantineInfo>();
        try
        {
            if (!Directory.Exists(Folder))
            {
                return found;
            }

            foreach (var directory in new DirectoryInfo(Folder).EnumerateDirectories(QuarantinePrefix + "*"))
            {
                var stamp = directory.Name.AsSpan(QuarantinePrefix.Length);
                if (stamp.Length < TimestampFormat.Length
                    || !DateTime.TryParseExact(stamp[..TimestampFormat.Length], TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
                {
                    continue;
                }

                var files = directory.GetFiles();
                found.Add(new SqliteQuarantineInfo(directory.Name, utc, files.Select(f => f.Name).Order(StringComparer.Ordinal).ToList(), files.Sum(f => f.Length)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not list the quarantine folders of {File}", FilePath);
        }

        return found.OrderByDescending(q => q.Utc).ThenByDescending(q => q.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// <i>Restore snapshot</i> in the running server. On a healthy database, under the writer lock: a pre-operation
    /// snapshot of the current state (whose rotation never deletes the snapshot being restored), then, in the same
    /// hold, the snapshot is copied into the live database with <c>BackupDatabase</c>, this database's pools cleared
    /// first and no connection of ours open, so the live database stays in WAL mode and nothing beside it changes; an
    /// older snapshot is then upgraded. No write can commit between the safety snapshot and the restore. On a damaged
    /// database (<see cref="SqliteDatabaseStatus.ReadOnlyCorrupt"/>) it is the corruption restore with this snapshot
    /// (<see cref="RecoverAsync(string, CancellationToken)"/>). The plugin then runs its verify sweep and clears its
    /// caches.
    /// </summary>
    /// <param name="name">A daily or pre-operation snapshot's file name, as <see cref="ListSnapshots"/> gives it.</param>
    /// <param name="cancellationToken">Cancels waiting for the database.</param>
    /// <returns>What was restored and the safety snapshot.</returns>
    /// <exception cref="PluginException">404 no snapshot of this database has that name; 409 the snapshot is from a newer
    /// plugin version or fails its integrity check, or the database is read-only for another reason; 503 the database
    /// can't be opened or stayed in use, or the snapshot couldn't be read just then.</exception>
    public async Task<SnapshotRestoreResult> RestoreSnapshotAsync(string name, CancellationToken cancellationToken)
    {
        var state = EnsureOpen();
        var snapshot = FindSnapshot(name);
        if (state.Status == SqliteDatabaseStatus.ReadOnlyCorrupt)
        {
            // The damaged database is kept in its quarantine folder (LastRecovery), not in a safety snapshot.
            await RecoverAsync(snapshot.Name, cancellationToken).ConfigureAwait(false);
            return new SnapshotRestoreResult(snapshot.Name, null, LoadedVersion ?? CurrentVersion, MigratedFrom, KeepSnapshotsBeforeUtc);
        }

        ThrowIfReadOnlyForAdmin(state);
        var version = VerifySnapshotForRestore(snapshot);

        // The writer lock first, then the safety snapshot (the writer → snapshot order of every path that takes both).
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? safety;
        int? migratedFrom;
        try
        {
            ThrowIfReadOnlyForAdmin(EnsureOpen());

            // The safety snapshot's rotation spares the snapshot being restored (the oldest pre-operation one, say).
            safety = await PreOpSnapshotAsync(SnapshotOperations.Restore, snapshot.Operation is null ? null : snapshot.Name, cancellationToken).ConfigureAwait(false);

            // Its check may have found the live database damaged: then the corruption restore is the way, not this one.
            ThrowIfReadOnlyForAdmin(EnsureOpen());
            string? damage;
            Exception? damageError;
            EnterExclusive();
            try
            {
                migratedFrom = RestoreCoreNotingDamage(snapshot, version, out damage, out damageError);
            }
            finally
            {
                _gate.ExitWriteLock();

                // Also when the restore failed part way: a cache that refills for nothing costs less than a stale one.
                Interlocked.Increment(ref _restores);
                Interlocked.Increment(ref _generation);
            }

            // The live database was damaged after all (a page no check before could read): marked outside the gate,
            // then the 409 of a damaged database, never a raw SqliteException.
            if (damage is not null)
            {
                MarkCorrupt("the restore: " + damage, damageError);
                ThrowIfReadOnlyForAdmin(EnsureOpen());
                throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.Corrupt, damageError);
            }
        }
        finally
        {
            _writeLock.Release();
        }

        AfterSnapshotRestored(snapshot);
        RememberRestore(snapshot);
        _logger.LogWarning(
            "Restored {File} from the snapshot {Snapshot} (schema {Version}); the state before was saved as {Safety}",
            FilePath,
            snapshot.Name,
            version,
            safety is null ? "(none)" : Path.GetFileName(safety));
        return new SnapshotRestoreResult(snapshot.Name, safety is null ? null : Path.GetFileName(safety), version, migratedFrom, KeepSnapshotsBeforeUtc);
    }

    /// <summary>
    /// The corruption restore for a database found damaged while the server runs
    /// (<see cref="SqliteDatabaseStatus.ReadOnlyCorrupt"/>); the same happens on its own when the database fails its
    /// check at open. The status says what was found then, so under the writer lock the database in place is checked
    /// again first, on a copy of it with its <c>-wal</c> and <c>-journal</c> as found (the <c>-shm</c> left out), as a
    /// restart would open it: one that passes <c>PRAGMA integrity_check</c> and holds a schema (an admin put a good
    /// copy back while the server runs, or the damage found was a read that failed) is refused with 409
    /// <see cref="StoreMessages.ReadableFileInPlace"/> and nothing is moved; a restart opens it (as for the JSON
    /// store). Then, with no connection of ours open and this database's pools cleared: the chosen snapshot (or the
    /// newest one that passes) is copied to a temporary file and checked with <c>PRAGMA integrity_check</c>; the
    /// database, its <c>-wal</c> and <c>-shm</c> are moved together into <c>quarantine-&lt;yyyyMMdd-HHmmss&gt;/</c>;
    /// the checked copy is renamed into place with no sidecars; the database is opened again (checked, upgraded). When
    /// no snapshot passes, nothing is moved (409); starting empty is
    /// <see cref="RecoverAsync(string, bool, CancellationToken)"/> with <c>startEmpty</c>. Changes made after the
    /// snapshot are lost; <see cref="SqliteRecoveryResult.LostHours"/> says how many hours that covers. Should a step
    /// after the move aside fail (the rename, the open, the check in place, the upgrade, a new empty database's
    /// schema), the copy or the new file goes, what was moved goes back where it was, the quarantine folder and the
    /// markers are as they were, and the answer says so (<see cref="SqliteMessages.RecoveryPutBack"/>: 503, or 409 for
    /// a snapshot that can't be upgraded); if a file can't go back, the answer and the banner name the folder it is in
    /// (<see cref="SqliteMessages.RecoveryNotPutBack"/>, as for the JSON store), and <see cref="RecoveryJournalPath"/>
    /// stays, so the next start puts it back first. Each step is in that journal before it is taken: a server stopped
    /// during the recovery leaves what the next open needs to put it all back. The check in place and its copy run in
    /// this request under the writer lock: seconds for User Ratings' sizes, and writes are refused anyway while the
    /// database is damaged.
    /// </summary>
    /// <param name="snapshotName">A snapshot's file name, or <c>null</c> for the newest one that passes its check.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer lock.</param>
    /// <returns>Where the damaged files went and what took their place.</returns>
    /// <exception cref="PluginException">404 no snapshot has that name; 409 the database isn't damaged (use
    /// <see cref="RestoreSnapshotAsync"/>), a database in place passes its check now (put back while the server runs:
    /// <see cref="StoreMessages.ReadableFileInPlace"/>; a restart opens it), the named snapshot fails its check, or none
    /// passes; 503 it can't be opened, stayed in use, couldn't be checked again or moved aside, or a snapshot couldn't be
    /// read just then.</exception>
    public Task<SqliteRecoveryResult> RecoverAsync(string? snapshotName, CancellationToken cancellationToken)
        => RecoverAsync(snapshotName, startEmpty: false, cancellationToken);

    /// <summary>
    /// The corruption restore as <see cref="RecoverAsync(string, CancellationToken)"/>, or, with
    /// <paramref name="startEmpty"/>, the admin's explicit choice to start empty: no snapshot is restored, the damaged
    /// database (or what was found in place of a missing one) is moved into a quarantine folder, a new empty database is
    /// created (<see cref="SqliteDatabaseStatus.RecoveredEmpty"/>), and the daily snapshots taken before it are kept by
    /// <see cref="KeepSnapshotsMarkerPath"/> until one of them is restored. The kit never starts empty on its own.
    /// </summary>
    /// <param name="snapshotName">A snapshot's file name, or <c>null</c>.</param>
    /// <param name="startEmpty">Start empty instead of restoring a snapshot; <paramref name="snapshotName"/> must be <c>null</c>.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer lock.</param>
    /// <returns>Where the damaged files went and what took their place.</returns>
    /// <exception cref="PluginException">400 a snapshot and <paramref name="startEmpty"/> both given; else as
    /// <see cref="RecoverAsync(string, CancellationToken)"/>.</exception>
    public async Task<SqliteRecoveryResult> RecoverAsync(string? snapshotName, bool startEmpty, CancellationToken cancellationToken)
    {
        if (startEmpty && snapshotName is not null)
        {
            throw PluginException.Invalid("Choose a snapshot to restore or start empty, not both.");
        }

        var state = EnsureOpen();
        if (state.Status != SqliteDatabaseStatus.ReadOnlyCorrupt)
        {
            throw PluginException.Conflict("The database passed its checks, so there is nothing to recover; restore a snapshot instead.");
        }

        var snapshot = snapshotName is null ? null : FindSnapshot(snapshotName);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (EnsureOpen().Status != SqliteDatabaseStatus.ReadOnlyCorrupt)
            {
                throw PluginException.Conflict("The database was restored in the meantime.");
            }

            // The status says what was found at open or since; an admin may have put a good database back in place
            // since, which this would quarantine as damaged (as for the JSON store).
            ThrowIfReadableDatabaseInPlace();
            EnterExclusive();
            try
            {
                var current = EnsureOpen();
                return RecoverAtRuntime(current.Problem ?? "found damaged", snapshot, startEmpty, damaged: !current.Missing);
            }
            finally
            {
                _gate.ExitWriteLock();

                // Also when it failed after the files changed (the next use opens them): caches refill rather than go stale.
                Interlocked.Increment(ref _restores);
                Interlocked.Increment(ref _generation);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Gets the data for an export's <c>Data</c> with the schema version it is at, read in one transaction so
    /// it is one state of the data. Read-only databases export faithfully or not at all, as the JSON store does: after a
    /// failed upgrade, for a newer version's database and for a damaged one it is 503.
    /// </summary>
    /// <param name="read">Builds the plugin's <c>Data</c> object; every command must be given the transaction.</param>
    /// <returns>The data at <see cref="CurrentVersion"/>.</returns>
    /// <exception cref="PluginException">503 as above, when the database can't be opened, or when another connection kept it
    /// locked for more than <see cref="CommandTimeoutSeconds"/> (<see cref="SqliteMessages.Busy"/>).</exception>
    public StoreExportData ExportData(Func<SqliteConnection, SqliteTransaction, JsonObject> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var state = EnsureOpen();
        switch (state.Status)
        {
            case SqliteDatabaseStatus.ReadOnlyMigrationFailed:
                throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.ExportMigrationFailed);
            case SqliteDatabaseStatus.ReadOnlyNewerVersion:
                throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.ExportNewerVersion);
            case SqliteDatabaseStatus.ReadOnlyCorrupt:
                throw new PluginException(PluginErrorKind.Unavailable, state.Missing ? SqliteMessages.Missing : SqliteMessages.ExportCorrupt);
        }

        var data = Read(connection =>
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            var result = read(connection, transaction);
            transaction.Commit();
            return result;
        });
        return new StoreExportData(CurrentVersion, data);
    }

    /// <summary>
    /// Clears this database's connection pools (never every pool in the process: Jellyfin's <c>jellyfin.db</c> is
    /// pooled in it too), which checkpoints the WAL and lets go of the file. The kit's hosted service calls it when the
    /// server stops; later uses open new connections.
    /// </summary>
    /// <param name="reason">Why, for the log.</param>
    /// <returns><c>free</c> when no handle to the file is left, <c>missing</c>, <c>locked</c>, or <c>error</c>.</returns>
    public string Release(string reason)
    {
        try
        {
            ReleaseConnections();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release the connections to {File} ({Reason})", FilePath, reason);
            return "error";
        }

        var outcome = SqliteFiles.TryOpenExclusive(FilePath);
        _logger.LogInformation(
            "Released the connections to {File} ({Reason}): the file is {Outcome}, sidecars left: {Sidecars}",
            FilePath,
            reason,
            outcome,
            SqliteFiles.ListSidecars(FilePath).Count);
        return outcome;
    }

    /// <summary>
    /// Describes the database for Diagnostics: its status, versions, last checks, snapshots, quarantine folders
    /// and the last recovery. Opens it on first use and never throws.
    /// </summary>
    /// <returns>Plain values.</returns>
    public IDictionary<string, object?> Describe()
    {
        var state = TryEnsureOpen();
        var quarantines = ListQuarantines();
        IReadOnlyList<StoreSnapshotInfo> snapshots;
        try
        {
            snapshots = ListSnapshots();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            snapshots = [];
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Engine"] = "SQLite",
            ["Name"] = StoreName,
            ["File"] = FilePath,
            ["Version"] = state?.SchemaVersion,
            ["CurrentVersion"] = CurrentVersion,
            ["Status"] = (state?.Status ?? SqliteDatabaseStatus.Unavailable).ToString(),
            ["ReadOnly"] = state is null || IsReadOnlyStatus(state.Status),
            ["Message"] = state is null ? UnavailableMessage : state.Message,
            ["Notice"] = Notice,
            ["Error"] = state is null ? _lastOpenError : null,
            ["MigratedFrom"] = state?.MigratedFrom,
            ["Generation"] = Generation,
            ["LastQuickCheck"] = _lastQuickCheck?.ToDictionary(),
            ["LastSnapshotUtc"] = LastSnapshotUtc,
            ["KeepSnapshotsBeforeUtc"] = KeepSnapshotsBeforeUtc,
            ["DailySnapshots"] = snapshots.Count(s => s.Kind == SnapshotKind.Daily),
            ["PreOpSnapshots"] = snapshots.Count(s => s.Kind == SnapshotKind.PreOp),
            ["NewestSnapshot"] = snapshots.Count == 0 ? null : snapshots[0].ToDictionary(),
            ["Recovery"] = _lastRecovery?.ToDictionary(),
            ["Reindexed"] = _lastReindex?.ToDictionary(),
            ["DamageMarker"] = File.Exists(DamageMarkerPath),
            ["LastRestore"] = ReadLastRestore() is { } last ? new Dictionary<string, object?>(StringComparer.Ordinal) { ["Snapshot"] = last.Name, ["Utc"] = last.Utc } : null,
            ["Quarantines"] = quarantines.Take(20).Select(q => q.ToDictionary()).ToList(),
            ["QuarantineCount"] = quarantines.Count,
            ["Checkpoint"] = DescribeCheckpoint()
        };
    }

    /// <summary>
    /// Describes the requested checkpoints (<see cref="RequestCheckpoint"/>) for Diagnostics' <c>Checkpoint</c>: whether one
    /// is pending and whether a round runs now, the requests counted and the latest one a complete checkpoint covered, when
    /// the last one completed and the last try ran, its outcome (<c>Complete</c>, <c>Readers</c>: another connection read an
    /// older snapshot, <c>Writer</c>: a write held the writer lock, <c>ReadOnly</c>, <c>Failed</c>), and the rounds whose
    /// tries ran out. A probe waits for <c>Pending</c> false to know a deletion's checkpoint is done.
    /// </summary>
    /// <returns>Plain values.</returns>
    public IDictionary<string, object?> DescribeCheckpoint()
    {
        lock (_checkpointLock)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Pending"] = _checkpointCompleted < _checkpointRequested,
                ["Running"] = _checkpointRound is not null,
                ["Requested"] = _checkpointRequested,
                ["Completed"] = _checkpointCompleted,
                ["LastCompleteUtc"] = _lastCheckpointUtc,
                ["LastTryUtc"] = _lastCheckpointTryUtc,
                ["LastOutcome"] = _lastCheckpointOutcome,
                ["FailedRounds"] = _checkpointRoundsFailed
            };
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // A requested checkpoint stops: no new try, and a try running now (which holds the writer lock) is waited for.
        _checkpointStop.Cancel();
        try
        {
            _writeLock.Wait(TimeSpan.FromSeconds(CommandTimeoutSeconds));
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            ReleaseConnections();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not release the connections to {File} on dispose", FilePath);
        }
        finally
        {
            ReleaseCorruptGuard();
        }

        _writeLock.Dispose();
        _snapshotLock.Dispose();
        _gate.Dispose();
        _checkpointStop.Dispose();
    }

    /// <summary>
    /// Tells whether an exception is a failure to bind or load the server's SQLite assemblies, as opposed to an error
    /// of an operation.
    /// </summary>
    /// <param name="ex">The exception.</param>
    /// <returns><c>true</c> for a binding failure.</returns>
    internal static bool IsBindingFailure(Exception ex)
        => ex switch
        {
            FileNotFoundException f => f.FileName is { } name && (name.StartsWith("Microsoft.Data.Sqlite", StringComparison.OrdinalIgnoreCase) || name.StartsWith("SQLitePCLRaw", StringComparison.OrdinalIgnoreCase)),
            FileLoadException or TypeLoadException or MissingMemberException or BadImageFormatException or TypeInitializationException or DllNotFoundException or EntryPointNotFoundException => true,
            _ => false
        };

    // The kit's admin data operations answer 409 while the database is read-only (the JSON store's rule).
    internal void ThrowIfReadOnlyForAdmin() => ThrowIfReadOnlyForAdmin(EnsureOpen());

    private static void ThrowIfReadOnlyForAdmin(OpenState state)
    {
        if (IsReadOnlyStatus(state.Status))
        {
            throw new PluginException(PluginErrorKind.Conflict, state.Message ?? ReadOnlyMessage(state.Status))
            {
                Code = state.Status == SqliteDatabaseStatus.ReadOnlyCorrupt ? DamagedCode : null
            };
        }
    }

    private static bool IsReadOnlyStatus(SqliteDatabaseStatus status)
        => status is SqliteDatabaseStatus.ReadOnlyNewerVersion or SqliteDatabaseStatus.ReadOnlyMigrationFailed or SqliteDatabaseStatus.ReadOnlyCorrupt or SqliteDatabaseStatus.Unavailable;

    private static string ReadOnlyMessage(SqliteDatabaseStatus status) => status switch
    {
        SqliteDatabaseStatus.ReadOnlyNewerVersion => SqliteMessages.NewerVersion,
        SqliteDatabaseStatus.ReadOnlyMigrationFailed => SqliteMessages.MigrationFailed,
        SqliteDatabaseStatus.ReadOnlyCorrupt => SqliteMessages.Corrupt,
        _ => SqliteMessages.Unavailable
    };

    private static void ThrowIfReadOnly(OpenState state)
    {
        if (IsReadOnlyStatus(state.Status))
        {
            throw new PluginException(
                PluginErrorKind.Unavailable,
                state.Missing ? SqliteMessages.Missing : state is { Status: SqliteDatabaseStatus.ReadOnlyCorrupt, IndexesOnly: true } ? SqliteMessages.IndexesDamaged : ReadOnlyMessage(state.Status));
        }
    }

    private static bool IsCorruption(SqliteException ex) => ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase;

    // SQLITE_BUSY (5) and SQLITE_LOCKED (6): another connection (another process, a backup tool, an admin's sqlite3 shell)
    // held a lock for longer than the command timeout. Never damage.
    private static bool IsBusy(SqliteException ex) => ex.SqliteErrorCode is SqliteBusy or SqliteLocked;

    // Whether a file is there but this process may not read it (an ACL), which no retry changes; false when it can be
    // opened, is in use (a sharing or lock violation) or is gone.
    private static bool MayNotRead(string path)
    {
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // No SQLite type here: it describes a failure to open, which may be a failure to bind Microsoft.Data.Sqlite itself.
    private static string DescribeError(Exception ex) => ex.GetType().Name + ": " + ex.Message;

    private static string DescribeSqliteError(SqliteException ex)
        => string.Create(CultureInfo.InvariantCulture, $"SQLite error {ex.SqliteErrorCode} ({ex.SqliteExtendedErrorCode}): {ex.Message}");

    private static SqliteConnection OpenConnection(string connectionString, string? pragmas)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            if (pragmas is not null)
            {
                Execute(connection, null, pragmas);
            }

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities: the kit's own pragmas and the plugin's migration steps, never user input.
        command.CommandText = sql;
#pragma warning restore CA2100
        return command;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = CreateCommand(connection, transaction, sql);
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = CreateCommand(connection, transaction, sql);
        return command.ExecuteScalar();
    }

    private static int ReadUserVersion(SqliteConnection connection, SqliteTransaction? transaction)
        => Convert.ToInt32(Scalar(connection, transaction, "PRAGMA user_version;"), CultureInfo.InvariantCulture);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string FileConnectionString(string path, bool readOnly)
        => new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = CommandTimeoutSeconds
        }.ToString();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ClearPool(string? connectionString)
    {
        if (connectionString is null)
        {
            return;
        }

        using var connection = new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(connection);
    }

    private static List<string> ForeignKeyViolations(SqliteConnection connection, SqliteTransaction transaction)
    {
        var rows = new List<string>();
        using var command = CreateCommand(connection, transaction, "PRAGMA foreign_key_check;");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{reader.GetString(0)} row {(reader.IsDBNull(1) ? "?" : reader.GetInt64(1).ToString(CultureInfo.InvariantCulture))} -> {reader.GetString(2)}"));
        }

        return rows;
    }

    private OpenState EnsureOpen()
    {
        var state = _state;
        if (state is not null)
        {
            return state;
        }

        state = EnsureOpenLocked(out var walLeft);

        // A -wal with frames left at a writable open (the process before stopped with a checkpoint still pending, as a
        // kill or a power cut stops it): a checkpoint is asked for, as the write that left them had, so the earlier
        // versions of a deleted row's pages leave the database file and the -wal in the background soon after the
        // start, not at the next deletion or the daily maintenance. A request is in memory only, so each start that
        // finds frames asks again until one completes.
        if (walLeft)
        {
            RequestCheckpoint();
        }

        return state;
    }

    // Whether the -wal holds frames before the first connection of an open (OpenCore): what the process before left.
    private bool HasWalFrames()
    {
        try
        {
            var wal = new FileInfo(FilePath + "-wal");
            return File.Exists(FilePath) && wal.Exists && wal.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not read the size of the -wal of {File}", FilePath);
            return false;
        }
    }

    private OpenState EnsureOpenLocked(out bool walLeft)
    {
        walLeft = false;
        OpenState? state;
        lock (_openLock)
        {
            state = _state;
            if (state is not null)
            {
                return state;
            }

            ObjectDisposedException.ThrowIf(_disposed, this);

            // A locked file costs SQLite's own retries (about 1.5 s on Windows) at every attempt; requests that come in the
            // meantime get the 503 at once.
            var now = UtcNow().Ticks;
            if (now < _nextOpenAttemptTicks)
            {
                throw new PluginException(PluginErrorKind.Unavailable, UnavailableMessage);
            }

            try
            {
                state = OpenCore();
            }
            catch (Exception ex)
            {
                _lastOpenError = DescribeError(ex);
                _unavailableMessage = ex is RetryLaterException { PublicMessage: { } message } ? message : null;
                _nextOpenAttemptTicks = now + OpenRetryInterval.Ticks;
                if (!_openFailureLogged)
                {
                    _openFailureLogged = true;
                    _logger.LogError(ex, "Could not open the database {File}; nothing was changed, and it is tried again at the next use after {Seconds} s", FilePath, OpenRetryInterval.TotalSeconds);
                }
                else
                {
                    _logger.LogDebug(ex, "Could not open the database {File}", FilePath);
                }

                throw new PluginException(PluginErrorKind.Unavailable, UnavailableMessage, ex);
            }

            if (_openFailureLogged)
            {
                _openFailureLogged = false;
                _logger.LogInformation("Opened the database {File} after an earlier failure", FilePath);
            }

            _lastOpenError = null;
            _unavailableMessage = null;
            _snapshotInUseLogged = null;
            walLeft = _walFramesAtOpen && state.Status is (SqliteDatabaseStatus.Ok or SqliteDatabaseStatus.Migrated);
            _state = state;
            return state;
        }
    }

    private OpenState? TryEnsureOpen()
    {
        try
        {
            return EnsureOpen();
        }
        catch (PluginException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return _state;
        }
    }

    private void NoteBindingFailure(Exception ex)
    {
        _lastOpenError = DescribeError(ex);
        _logger.LogError(ex, "The server's Microsoft.Data.Sqlite can't be used by this build; {File} is unavailable", FilePath);
    }

    private void EnterShared()
    {
        if (!_gate.TryEnterReadLock(GateTimeout))
        {
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.Busy);
        }
    }

    private void EnterExclusive()
    {
        if (!_gate.TryEnterWriteLock(GateTimeout))
        {
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.Busy);
        }
    }

    private bool CanSnapshot(string kind)
    {
        var status = TryEnsureOpen()?.Status ?? SqliteDatabaseStatus.Unavailable;
        if (IsReadOnlyStatus(status))
        {
            _logger.LogDebug("Skipped the {Kind} snapshot of {File}: the database is read-only ({Status})", kind, FilePath, status);
            return false;
        }

        return true;
    }

    private async Task<string?> PreOpSnapshotAsync(string operation, string? spare, CancellationToken cancellationToken)
    {
        SnapshotOperations.Require(operation);
        if (!CanSnapshot(operation))
        {
            return null;
        }

        await _snapshotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The live database is checked first, on a connection of its own (a pooled one's page cache can hide damage
            // written to the file from outside). Damaged: no snapshot, so a damaged copy never pushes a good one out of the
            // rotation, and the database is marked damaged; the caller's next check then answers as for a damaged database.
            return CheckBeforeSnapshot(operation) ? TakePreOpSnapshot(operation, spare) : null;
        }
        finally
        {
            _snapshotLock.Release();
        }
    }

    // Under _snapshotLock: integrity_check of the live database before a pre-operation snapshot. False when it is
    // damaged (marked so); a check that couldn't read part of the file says nothing about the data and the snapshot
    // goes ahead, its copy checked as always.
    private bool CheckBeforeSnapshot(string operation)
    {
        if (TryEnsureOpen() is not { Missing: false })
        {
            return true;
        }

        SqliteCheckResult check;
        try
        {
            check = CheckLiveFile(SqliteCheckResult.IntegrityCheck);
        }
        catch (Exception ex) when (IsBindingFailure(ex))
        {
            NoteBindingFailure(ex);
            return true;
        }

        if (check.IsInconclusive)
        {
            _logger.LogWarning("The integrity_check of {File} before the {Operation} snapshot couldn't read part of the file ({Error}); the snapshot goes ahead", FilePath, operation, check.IoError);
            return true;
        }

        if (!check.Ok)
        {
            _logger.LogError("The integrity_check of {File} before the {Operation} snapshot failed ({Check}); no snapshot was taken and the earlier ones are kept", FilePath, operation, check.Summary);
            MarkCorrupt("integrity_check before the " + operation + " snapshot: " + check.Summary, null, IsIndexesOnly(check));
            return false;
        }

        return true;
    }

    // Under _snapshotLock: the daily expiry of the pre-operation snapshots and copies kept by age (PreOpKeepWithin).
    private void ExpirePreOp(DateTime utc)
    {
        if (PreOpKeepWithin is not { } within)
        {
            return;
        }

        var deleted = SnapshotRotation.RotatePreOp(SnapshotDirectory, StoreName, Extension, SnapshotOperations.ToKeep, _logger, nowUtc: utc, companionSuffixes: SqliteFiles.SidecarSuffixes, keepNames: KeptForRotation()?.Names, keepWithin: within).Count;
        foreach (var copy in PreOpCopies)
        {
            deleted += SnapshotRotation.RotatePreOp(SnapshotDirectory, Path.GetFileNameWithoutExtension(copy), Path.GetExtension(copy), SnapshotOperations.ToKeep, _logger, nowUtc: utc, keepWithin: within).Count;
        }

        if (deleted > 0)
        {
            _logger.LogInformation("Deleted {Count} pre-operation snapshots and copies of {File} older than {Days} days", deleted, FilePath, within.TotalDays);
        }
    }

    // Under _snapshotLock, or while the database is being opened (nothing else can snapshot then).
    private string? TakePreOpSnapshot(string operation, string? spare)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var path = SnapshotRotation.NewPreOpPath(SnapshotDirectory, StoreName, operation, Extension, now);
        if (!WriteSnapshot(path))
        {
            return null;
        }

        var deleted = SnapshotRotation.RotatePreOp(SnapshotDirectory, StoreName, Extension, SnapshotOperations.ToKeep, _logger, spare, nowUtc: now, companionSuffixes: SqliteFiles.SidecarSuffixes, keepNames: KeptForRotation()?.Names, keepWithin: PreOpKeepWithin);
        _logger.LogInformation("Took the pre-operation snapshot {Snapshot} of {File} ({Operation}); rotation deleted {Deleted} older ones", Path.GetFileName(path), FilePath, operation, deleted.Count);
        return path;
    }

    private bool WriteSnapshot(string path)
    {
        try
        {
            return WriteSnapshotCore(path);
        }
        catch (Exception ex) when (IsBindingFailure(ex))
        {
            NoteBindingFailure(ex);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not write the snapshot {Snapshot} of {File}", path, FilePath);
            return false;
        }
    }

    private StoreSnapshot FindSnapshot(string? name)
        => SnapshotRotation.List(SnapshotDirectory, StoreName, Extension)
            .Concat(SnapshotRotation.ListPreOp(SnapshotDirectory, StoreName, Extension))
            .FirstOrDefault(s => string.Equals(s.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw PluginException.NotFound("No snapshot of this data has that name.");

    // Checks a snapshot before a restore: from this or an older version, and passing integrity_check. Returns its version.
    private int VerifySnapshotForRestore(StoreSnapshot snapshot)
    {
        if (!SqliteFiles.TryReadHeader(snapshot.Path, out var read))
        {
            // No permission never passes by trying again; a snapshot in use does (the JSON store's rule).
            if (MayNotRead(snapshot.Path))
            {
                throw PluginException.Conflict("The snapshot " + snapshot.Name + " can't be restored: the server has " + NoPermission + ".");
            }

            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.SnapshotInUse(snapshot.Name));
        }

        var header = read ?? throw PluginException.Conflict("The snapshot " + snapshot.Name + " isn't a SQLite database.");
        if (header.UserVersion > CurrentVersion)
        {
            throw PluginException.Conflict(string.Create(
                CultureInfo.InvariantCulture,
                $"The snapshot {snapshot.Name} was written by a newer plugin version (schema {header.UserVersion}; this version reads up to {CurrentVersion})."));
        }

        SqliteCheckResult check;
        try
        {
            check = CheckFile(snapshot.Path);
        }
        catch (Exception ex) when (IsBindingFailure(ex))
        {
            NoteBindingFailure(ex);
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.Unavailable, ex);
        }

        if (check.IsInconclusive)
        {
            _logger.LogWarning("The snapshot {Snapshot} of {File} couldn't be checked just now ({Error}); nothing was restored", snapshot.Name, FilePath, check.IoError);
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.SnapshotUnavailable);
        }

        if (!check.Ok)
        {
            throw PluginException.Conflict("The snapshot " + snapshot.Name + " failed its integrity check: " + check.FirstMessage);
        }

        return header.UserVersion;
    }

    // After an admin's logical restore (RestoreSnapshotAsync): only one of the kept snapshots restored brings the data
    // back and releases them; after one taken since (undoing "start empty, then import" with its import snapshot, say),
    // whatever its name's date, they stay kept (the clock may have been behind, as for the JSON store). An incident (a
    // corruption restore, at open or an admin's, a start empty) never releases the marker; it records the snapshots
    // there are then (KeepSnapshotsAtIncident).
    private void AfterSnapshotRestored(StoreSnapshot snapshot)
    {
        var kept = _kept;
        if (kept is not null && kept.ReleasedBy(snapshot))
        {
            ReleaseKeptSnapshots();
        }
        else if (kept is not null)
        {
            _logger.LogWarning(
                "{Snapshot} isn't one of the {Count} snapshots of {File} kept since its last incident on {SinceUtc} UTC (it was taken since, or its date can't tell); those are still kept until one of them is restored",
                snapshot.Name,
                kept.Names.Count,
                FilePath,
                kept.SinceUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        }
    }

    private void MarkCorrupt(string reason, Exception? ex, bool indexesOnly = false)
    {
        OpenState? before;
        lock (_openLock)
        {
            before = _state;
            if (before is null || before.Status is SqliteDatabaseStatus.ReadOnlyCorrupt or SqliteDatabaseStatus.ReadOnlyNewerVersion)
            {
                before = null;
            }
            else
            {
                // Reads go on through read-only connections, which never checkpoint.
                _state = before with
                {
                    Status = SqliteDatabaseStatus.ReadOnlyCorrupt,
                    Message = indexesOnly
                        ? "The data's indexes failed their integrity check (" + reason + "); the rows themselves read intact, but nothing can be changed. Restart the server to rebuild the indexes (a copy of the data as it is now is kept first), or restore a snapshot."
                        : "The data failed its integrity check (" + reason + "), so nothing can be changed. Restore a snapshot, or restart the server to restore the newest good snapshot automatically.",
                    Problem = reason,
                    ReadOnlyConnections = true,
                    IndexesOnly = indexesOnly
                };
            }
        }

        if (before is not null)
        {
            _logger.LogError(ex, "The database {File} is damaged ({Reason}); it is read-only until a snapshot is restored", FilePath, reason);
            WriteDamageMarker(reason, indexesOnly);

            // The read-write connections in the pool go now, while a read-only one holds the file: none of them closes
            // last later, which would checkpoint the WAL into the damaged file and delete it. Inside the gate (shared, or
            // again by the thread that holds it), so no restore is moving the file meanwhile.
            if (!_gate.TryEnterReadLock(GateTimeout))
            {
                return;
            }

            try
            {
                HoldCorruptGuard();
                ClearPool(_pooledConnectionString);
            }
            catch (Exception clear)
            {
                _logger.LogDebug(clear, "Could not close the read-write connections to the damaged {File}", FilePath);
            }
            finally
            {
                _gate.ExitReadLock();
            }
        }
    }

    // Inside the gate: no restore is under way, so _state is current and no file is being moved.
    private void HoldCorruptGuardIfDamaged()
    {
        if (_state is { Status: SqliteDatabaseStatus.ReadOnlyCorrupt, Missing: false })
        {
            HoldCorruptGuard();
        }
    }

    // Closes this database's connections: while it is damaged, with a read-only connection holding the file meanwhile, so
    // the WAL stays as it was found; the guard held since closes last.
    private void ReleaseConnections()
    {
        if (_state is { Status: SqliteDatabaseStatus.ReadOnlyCorrupt })
        {
            ClearPoolsKeepingFiles();
        }
        else
        {
            ClearPools();
        }

        ReleaseCorruptGuard();
    }

    private void ReleaseCorruptGuard()
    {
        IDisposable? guard;
        lock (_guardLock)
        {
            guard = _corruptGuard;
            _corruptGuard = null;
        }

        guard?.Dispose();
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;

    private string Timestamp() => UtcNow().ToString(TimestampFormat, CultureInfo.InvariantCulture);

    // At every open attempt, before anything rotates: the marker as the JSON store reads it (KeepSnapshotsMarker.Read),
    // and a development build's marker of the time alone (before the names) read as it meant: the snapshots dated
    // before it recorded by name once, only one of them dated before that time releasing them.
    private void LoadKeepSnapshotsMarker()
        => _kept = KeepSnapshotsMarker.Read<SqliteDatabaseStatus>(KeepSnapshotsMarkerPath, FilePath, NamesDatedBefore, JsonStoreFormat.Options, _logger, _timeProvider, readsPlainTime: true);

    // At every incident (a restore at open, an admin's recovery, a start empty): every snapshot there is now, daily and
    // pre-operation, is kept from now on, by name, the earlier kept ones among them (as for the JSON store: a snapshot
    // taken after this while the clock is behind is dated before any time that covers the ones there are, so a time
    // can't tell them apart). The marker also holds the later of now and the newest snapshot's time plus a second,
    // never moved back (KeepSnapshotsBeforeUtc). With no snapshot at all there is nothing to keep, and no marker.
    private void KeepSnapshotsAtIncident(DateTime nowUtc, SqliteDatabaseStatus incident, string reason)
    {
        var snapshots = SnapshotRotation.List(SnapshotDirectory, StoreName, Extension)
            .Concat(SnapshotRotation.ListPreOp(SnapshotDirectory, StoreName, Extension))
            .ToList();
        var kept = KeepSnapshotsMarker.Record(snapshots, nowUtc, incident, _kept);
        if (kept is null)
        {
            ReleaseKeptSnapshots(restored: false);
            return;
        }

        _kept = kept;
        Interlocked.Exchange(ref _keptSnapshotsLogged, 0);
        if (KeepSnapshotsMarker.Write(KeepSnapshotsMarkerPath, kept, reason, JsonStoreFormat.Options, _logger, FilePath))
        {
            _logger.LogInformation("Recorded in {Marker} that the {Count} snapshots of {File} there are now are to be kept", KeepSnapshotsMarkerPath, kept.Names.Count, FilePath);
        }
    }

    // The names of the snapshots there are, daily and pre-operation, dated before a time.
    private HashSet<string> NamesDatedBefore(DateTime utc)
        => SnapshotRotation.NamesBefore(SnapshotDirectory, StoreName, Extension, utc);

    // Snapshots dated more than a day after now (taken while the clock was wrong, or it is wrong now), apart from one:
    // their names say nothing about how new their data is, so a restore tries them last and the banner names them.
    private List<string> DatedLater(string? except)
    {
        var now = UtcNow();
        return SnapshotRotation.List(SnapshotDirectory, StoreName, Extension)
            .Concat(SnapshotRotation.ListPreOp(SnapshotDirectory, StoreName, Extension))
            .Where(s => SnapshotRotation.IsFutureDated(s, now) && !string.Equals(s.Name, except, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.Utc)
            .Select(s => s.Name)
            .ToList();
    }

    // The kept snapshots for a rotation, daily or pre-operation, just after a snapshot was written into the folder (so
    // the folder is there and can be listed): one Warning per process while there are any, naming the marker, as the
    // JSON store's WarnOfKeptSnapshots does, so kept snapshots never pile up unmentioned. A marker none of whose
    // snapshots is there any more (deleted by hand, or moved away) stays until a restore of one of them or an admin
    // deletes it: it protects them should they come back (a backup of snapshots/ put back), and it keeps no other
    // snapshot, but its Warning and Diagnostics line stay too. The JSON store differs here: it releases such a marker,
    // with an Information, at its next daily snapshot (JsonDocumentStore.ReleaseIfNoneIsLeft).
    private KeptSnapshots<SqliteDatabaseStatus>? KeptForRotation()
    {
        var kept = _kept;
        if (kept is null)
        {
            return null;
        }

        var since = kept.SinceUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (Interlocked.Exchange(ref _keptSnapshotsLogged, 1) == 0)
        {
            _logger.LogWarning(
                "{File} was restored from a snapshot, or started empty, after its data was found damaged or missing; the earlier snapshots in {Directory}, daily and pre-operation (the {Count} there were on {SinceUtc} UTC), are kept until one of them is restored or {Marker} is deleted",
                FilePath,
                SnapshotDirectory,
                kept.Names.Count,
                since,
                Path.GetFileName(KeepSnapshotsMarkerPath));
        }

        return kept;
    }

    // After a restore of a kept snapshot (restored): the data is back, the kept snapshots rotate normally again. Else an
    // incident with no snapshot at all: there is nothing to keep.
    private void ReleaseKeptSnapshots(bool restored = true)
    {
        Interlocked.Exchange(ref _keptSnapshotsLogged, 0);
        if (Interlocked.Exchange(ref _kept, null) is null && !File.Exists(KeepSnapshotsMarkerPath))
        {
            return;
        }

        try
        {
            File.Delete(KeepSnapshotsMarkerPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete {Marker}; the earlier snapshots stay protected after a restart", KeepSnapshotsMarkerPath);
        }

        if (restored)
        {
            _logger.LogInformation("A snapshot of {File} kept since its last incident was restored; its earlier snapshots rotate normally again", FilePath);
        }
    }

    // ---- SQLite work ----
    // The methods below that touch Microsoft.Data.Sqlite types are never inlined and are called only inside a catch, or
    // from members with a SQLite type in their signature, so a binding failure surfaces where it is caught.

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string PooledConnectionString()
        => _pooledConnectionString ??= new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = CommandTimeoutSeconds
        }.ToString();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string ReadOnlyConnectionString()
        => _readOnlyConnectionString ??= new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = true,
            DefaultTimeout = CommandTimeoutSeconds
        }.ToString();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string UnpooledConnectionString()
        => _unpooledConnectionString ??= new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = CommandTimeoutSeconds
        }.ToString();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ClearPools()
    {
        ClearPool(_pooledConnectionString);
        ClearPool(_readOnlyConnectionString);
    }

    // Clears the pools without letting SQLite change the damaged files: the last of our connections to close would
    // checkpoint the WAL into the database and delete it. A read-only connection held open meanwhile keeps its shared
    // lock on the file (in WAL mode a connection keeps it while open), so none of ours is the last; it closes last, and a
    // read-only connection never checkpoints. The database, its -wal and its -shm are then moved exactly as found.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ClearPoolsKeepingFiles()
    {
        SqliteConnection? guard = null;
        if (File.Exists(FilePath))
        {
            guard = new SqliteConnection(FileConnectionString(FilePath, readOnly: true));
            try
            {
                guard.Open();
                Scalar(guard, null, "PRAGMA user_version;");
            }
            catch (SqliteException ex)
            {
                // A file that isn't a database (SQLITE_NOTADB) has no WAL of its own to keep.
                _logger.LogDebug(ex, "Could not hold {File} open while its pools were cleared", FilePath);
            }
        }

        try
        {
            ClearPools();
        }
        finally
        {
            // The guard held while the database is damaged, then this one, last.
            ReleaseCorruptGuard();
            guard?.Dispose();
        }
    }

    // A read-only, unpooled connection to what a recovery put in the database's place, opened right after the rename
    // and held until the recovery's journal is deleted, or until its put back has cleared the pools; null when it can't
    // be opened (the open then finds the file isn't a database anyway).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private IDisposable? HoldPlacedGuard()
    {
        var guard = new SqliteConnection(FileConnectionString(FilePath, readOnly: true));
        try
        {
            // A test's stand-in for a guard that can't be opened (the put back's own ClearPoolsKeepingFiles then
            // carries it alone).
            RecoveryStepFault?.Invoke("guard");
            guard.Open();
            Scalar(guard, null, "PRAGMA user_version;");
            return guard;
        }
        catch (SqliteException ex)
        {
            guard.Dispose();
            _logger.LogDebug(ex, "Could not hold what the recovery put in place of {File} open", FilePath);
            return null;
        }
    }

    // Holds one read-only, unpooled connection to the damaged database open (ReadOnlyCorrupt) until the next restore,
    // Release or Dispose: Microsoft.Data.Sqlite closes idle pooled connections after a few minutes, and the last read-write
    // one to close would otherwise checkpoint the WAL into the damaged file, so the quarantine would no longer hold the
    // files as they were found.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HoldCorruptGuard()
    {
        lock (_guardLock)
        {
            if (_corruptGuard is not null || _disposed || !File.Exists(FilePath))
            {
                return;
            }

            var guard = new SqliteConnection(FileConnectionString(FilePath, readOnly: true));
            try
            {
                guard.Open();
                Scalar(guard, null, "PRAGMA user_version;");
                _corruptGuard = guard;
            }
            catch (SqliteException ex)
            {
                guard.Dispose();
                _logger.LogDebug(ex, "Could not hold the damaged {File} open", FilePath);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqliteConnection OpenForRead(OpenState state)
        => state.ReadOnlyConnections
            ? OpenConnection(ReadOnlyConnectionString(), ReadOnlyPragmas)
            : OpenConnection(PooledConnectionString(), WritablePragmas);

    // A quarantine folder that a recovery that didn't finish left while someone else's readable database is used as it
    // is, and whether it holds only the damaged database's log files.
    private sealed record KeptAsideFolder(string Folder, bool LogFilesOnly);

    // Missing: ReadOnlyCorrupt because the data wasn't there (the file missing or empty) and no snapshot could be restored;
    // reads are refused, so nothing creates the file.
    private sealed record OpenState(
        SqliteDatabaseStatus Status,
        int? LoadedVersion,
        int? SchemaVersion,
        int? MigratedFrom,
        string? Message,
        bool ReadOnlyConnections,
        string? Problem = null,
        bool Missing = false,
        bool IndexesOnly = false);

    // What a recovery captured before it moved anything, for PutBack: each marker's bytes (Known false when it couldn't be
    // read, and then it is left as the attempt wrote it; Bytes null when there was none), the kept snapshots, and the names
    // of the pre-operation snapshots there were.
    private sealed record RecoveryUndo(
        (bool Known, byte[]? Bytes) KeepMarker,
        (bool Known, byte[]? Bytes) LastRestore,
        KeptSnapshots<SqliteDatabaseStatus>? Kept,
        IReadOnlySet<string> PreOp);

    // A recovery moved the database aside and a later step failed: Failure says what (path-free), Moved how many files had
    // been moved, and Stuck the names that couldn't be moved back from Folder (none when everything is as it was).
    [SuppressMessage("Design", "CA1064:Exceptions should be public", Justification = "Never leaves SqliteDatabase: the recovery turns it into its answer or banner.")]
    [SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "Private; always made with what failed.")]
    private sealed class RecoveryFailedException(string failure, PluginErrorKind kind, string? folder, int moved, IReadOnlyList<string> stuck, Exception? inner)
        : Exception(failure, inner)
    {
        public string Failure { get; } = failure;

        public PluginErrorKind Kind { get; } = kind;

        public string? Folder { get; } = folder;

        public int Moved { get; } = moved;

        public IReadOnlyList<string> Stuck { get; } = stuck;
    }

    // The open can't decide yet (a check couldn't read part of the file, or a snapshot a restore needs couldn't be read):
    // nothing was moved, the database is Unavailable, and the next use after OpenRetryInterval tries again.
    [SuppressMessage("Design", "CA1064:Exceptions should be public", Justification = "Never leaves SqliteDatabase: EnsureOpen turns it into the 503 of an Unavailable database.")]
    [SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "Private; always made with its message.")]
    private sealed class RetryLaterException(string message) : IOException(message)
    {
        // The 503's sentence for clients (path-free), when it says more than SqliteMessages.Unavailable.
        public string? PublicMessage { get; init; }
    }
}
