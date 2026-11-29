using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Integration;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Activity;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Lifecycle;

/// <summary>
/// Keeps every rating on its item: the kit's library changes in the kit's order (Removed, then
/// the verify sweep when folders were removed, then Added and Updated), the move-journal catch-up (at startup and when
/// Library Maintenance calls <see cref="ItemMovedHookV1"/>), the ratings store as the kit's record owner (the verify sweep,
/// the re-resolution of detached rows), and the Ambiguous banner with its Activity Log entry.
/// </summary>
/// <remarks>
/// <para><b>Never detached because a library is briefly unavailable</b> (the data-safety rule). Before a rating detaches,
/// whether its item was removed (step 1) or the verify sweep found it missing, <see cref="LibraryAvailability"/> looks at its
/// stored path: while its library folder is missing, can't be read or is empty (an unmounted drive,
/// an external one for example; a mount point with nothing in it), while the file or folder is still on disk (a folder Jellyfin didn't
/// recognise), or while no library folder is known, the rating <b>stays attached</b> to the id it has. Jellyfin's item ids
/// come from their paths, so an item that comes back gets the same id and its ratings show again; one that comes back at
/// the same path under another id takes them there (an Exact match by path). Held ratings are listed in Diagnostics
/// (<c>Lifecycle.Held</c>, with when each was first held; <c>HeldCheckedUtc</c> is null until a verify sweep has looked
/// since the server started) and looked at again by every sweep, which detaches them once their folder is back and their
/// item is really gone. A hold never expires; an admin can detach held ratings at once (<see cref="DetachHeldAsync"/>, Data →
/// Detached &amp; ambiguous: Detach now). Nothing here ever deletes a rating.</para>
/// <para><b>Every rated item of a library folder at once</b>: a library folder that is there but holds
/// another drive's contents (its letter given to another volume) reads as available. When one pass (a batch's removals, or
/// a verify sweep) would detach every rated item of a library folder at once, at least <see cref="MassDetachMinItems"/> of
/// them and none of the folder's other rated items still there, they are held as
/// <see cref="LibraryAvailability.FolderUnavailable"/> instead (<c>Held[].MassDetach</c>, and a warning in the log). The
/// kit's resolver still looks at them for a batch's added and updated items, so a renamed folder that held every rated item
/// takes them along as it would detached ones; and at the startup and daily re-resolution
/// (<see cref="GetResolvable"/>) and right after a verify sweep holds them for the first time since the server started, so
/// the rename is followed when its batch never came (a restart between the scan and the batch).
/// A held rating moves only to an item in the library folder it was held in, and never onto an item its member rated too:
/// a copy in another library (which may be another drive's film), or the member's own rating there, leaves it held where it
/// is and touches nothing else, so it comes back when its item does. A former member's held rating, which the kit resolves
/// without a view, takes a copy anywhere, as their detached ones do. A mass removal split across two passes is not guarded
/// (a design limit: an unmounted drive goes in one post-scan pass, and ratings detached that way still come back by
/// id).</para>
/// <para><b>Another item at a held rating's path</b>: one of the rating's kind under another id takes it,
/// unless their strong ids contradict (another film put at the same path); a file of another kind (a Movie that came back
/// as a Video) takes it only when a strong id agrees. Otherwise the rating stops being held and is left <c>Ambiguous</c>
/// with that item as its candidate, where the admin sees it. The kit's resolver refuses such an Exact match too
/// (<see cref="RelinkPolicy.RefuseConflictingExact"/>).</para>
/// <para><b>Library changes</b>: (1) the ratings on a removed item, or on an item of a removed series, season
/// or album (one event for the folder), detach as <c>Removed</c>, their snapshot completed from the one the monitor
/// captured in the handler; (2) a batch with removed folders awaits the verify sweep, which detaches what a removed folder
/// took with it silently (a music artist's albums) as <c>Missing</c>; (3) updated items refresh the snapshots of the
/// ratings on them, compared with the stored ones after normalising the runtime (which has no column), so a metadata
/// refresh rewrites nothing; an item merged into another version (<c>PrimaryVersionId</c>) takes its ratings to the
/// primary, logged <c>Relink</c>, each one whose member can open the primary; (4) added and updated items take back held ratings at their path, then the detached
/// ratings they could match (the same id, the same path, a shared strong key, a move-journal line) are re-resolved through
/// the kit: an Exact match, or exactly one Strong candidate, relinks (<see cref="RelinkPolicy.Default"/>); several
/// candidates mark the rating <c>Ambiguous</c>. A renamed folder therefore detaches and relinks in one batch.</para>
/// <para><b>The conflict rule.</b> A rating that would move onto an item where the same member already has an attached
/// rating: the newer <c>UpdatedUtc</c> stays attached (the one already there on a tie), and the older one is detached as
/// <c>Ambiguous</c> and logged. A relink never changes what the member wrote, its stars, its times or its edit count.</para>
/// <para><b>At startup</b>, after the move-journal catch-up, the detached ratings are re-resolved once,
/// as the daily maintenance does, so a rating whose item came back while the server was off doesn't wait for 03:20.</para>
/// <para><b>Ambiguous</b>: a batch (or a catch-up, or a maintenance run) that creates new Ambiguous rows sets
/// <c>Meta.AmbiguousUtc</c> and writes one Activity Log entry; the dashboard shows the banner while
/// <c>Meta.AmbiguousUtc</c> is after <c>Meta.AmbiguousSeenUtc</c>, which the Data tab sets when the admin opens it.</para>
/// <para><b>Move journal</b>: Committed lines after the stored position (<c>Meta.MoveJournalId</c>,
/// <c>Meta.LastMoveSeq</c>), each moving the attached and detached ratings still on its <c>OldId</c> that were attached
/// before the line (a path used again gives an old id again) or moved there by an earlier line of the same catch-up,
/// under the conflict rule; a series or season line moves the container ids. A new journal id, or a journal behind the
/// stored position, replays it from the start.</para>
/// <para><b>Read-only data</b>: every pass checks the store first and does nothing while it is read-only; the kit
/// leaves a read-only owner alone.</para>
/// <para><b>The archive</b> (the detached ratings' retention): the maintenance's Archive step moves ratings detached longer than
/// <see cref="DetachedRetentionDays"/> into the kit's archive, whole and without a tombstone, and its Reattach step puts one
/// back, attached under the conflict rule, when its item is found again; held ratings are attached, so they are never
/// archived. A purge of archived lines is <see cref="ArchivedLinePurges"/>'s. The maintenance's own MergedVersions step (<see cref="MergeVersionsAsync"/>) moves
/// the ratings of versions merged while the server was off, as step 3 would have.</para>
/// <para>Logs name ratings and items by id and count them; names, review text and paths never reach Information.</para>
/// </remarks>
internal sealed partial class RatingsLibraryConsumer : KitBackgroundService, ILibraryChangeConsumer, IDetachedRecordOwner
{
    /// <summary>The owner's name: the archive's (<c>archive/userratings-archived.jsonl</c>) and Diagnostics'.</summary>
    public const string StoreName = "userratings";

    /// <summary>The longest <see cref="DetachedRetentionDays"/> taken (100 years); a larger setting is read as this.</summary>
    public const int MaxRetentionDays = 36500;

    /// <summary>The consumer's name in logs and Diagnostics <c>LibraryChanges</c>.</summary>
    public const string ConsumerName = "User Ratings";

    /// <summary>The <c>Meta</c> key of the move journal's id.</summary>
    public const string MoveJournalIdKey = "MoveJournalId";

    /// <summary>The <c>Meta</c> key of the last move-journal line applied.</summary>
    public const string LastMoveSeqKey = "LastMoveSeq";

    /// <summary>The <c>Meta</c> key of when new Ambiguous rows were last created.</summary>
    public const string AmbiguousUtcKey = "AmbiguousUtc";

    /// <summary>The <c>Meta</c> key of when the admin last opened Data → Detached &amp; ambiguous.</summary>
    public const string AmbiguousSeenUtcKey = "AmbiguousSeenUtc";

    /// <summary>The Activity Log entry's type.</summary>
    public const string ActivityType = "UserRatingsAmbiguous";

    /// <summary>The moderation log's reason for a rating moved to its item's primary version.</summary>
    public const string MergedVersionReason = "MergedVersion";

    /// <summary>The name of the maintenance's merged-version step (<see cref="MergeVersionsAsync"/>).</summary>
    public const string MergedVersionsStep = "MergedVersions";

    /// <summary>How many items a refresh looks up between two store writes.</summary>
    public const int BatchSize = 100;

    /// <summary>
    /// How many rated items of one library folder must be gone at once, with none of its rated items left, for the
    /// mass-detach guard to hold them: two, so one deleted item
    /// still detaches.
    /// </summary>
    public const int MassDetachMinItems = 2;

    /// <summary>The Activity Log entry's type for held ratings an admin detached.</summary>
    public const string HeldDetachedActivityType = "UserRatingsHeldDetached";

    /// <summary>The most rating ids one Activity Log entry names.</summary>
    public const int MaxIdsInActivity = 50;

    /// <summary>The most rating ids a pass's summary line in the server log names (each rating's own line is at Debug).</summary>
    public const int MaxIdsInLog = 20;

    /// <summary>
    /// How many <c>PrimaryVersionId</c> links a relink follows to the primary version at the end of a chain
    /// (Jellyfin can leave A -> B when B is merged into C later; seen on 10.11); a longer chain, or a cycle, leaves the rating on
    /// its version, logged once.
    /// </summary>
    public const int MaxVersionHops = 16;

    // The kinds whose item is a file, for which an item of another kind at the same path can be its replacement.
    private static readonly HashSet<string> FileKinds = new(StringComparer.Ordinal)
    {
        nameof(BaseItemKind.Movie), nameof(BaseItemKind.Episode), nameof(BaseItemKind.Video), nameof(BaseItemKind.MusicVideo),
        nameof(BaseItemKind.Trailer), nameof(BaseItemKind.Audio), nameof(BaseItemKind.AudioBook), nameof(BaseItemKind.Book)
    };

    private readonly IRatingsStore _store;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly MoveJournalReader _moves;
    private readonly Func<AttachedRecordVerifier> _verifier;
    private readonly Func<DetachedRecords> _detached;
    private readonly IActivityManager? _activity;
    private readonly Func<int> _retentionDays;
    private readonly SemaphoreSlim _catchUpLock = new(1, 1);
    private readonly Channel<bool> _catchUpRequests = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private readonly Action _hook;
    private readonly AsyncLocal<AmbiguousTally?> _tally = new();
    private readonly Lock _statusLock = new();
    private readonly Dictionary<Guid, HeldItem> _held = [];
    private readonly HashSet<Guid> _brokenChains = [];
    private (long Generation, IReadOnlyList<RatingsUserDataOwner.PendingPurge> Users, IReadOnlySet<Guid> Ids)? _pendingPurges;
    private IDictionary<string, object?>? _lastBatch;
    private IDictionary<string, object?>? _lastCatchUp;
    private IDictionary<string, object?>? _startupResolve;
    private bool _startupDone;
    private int _lastSweepHeld;
    private int _lookupFailures;
    private (DateTime Utc, int Count)? _archiveSuperseded;

    /// <summary>
    /// Initializes a new instance of the <see cref="RatingsLibraryConsumer"/> class.
    /// </summary>
    /// <param name="applicationHost">The server, for the startup gate.</param>
    /// <param name="store">The ratings store.</param>
    /// <param name="library">The library manager.</param>
    /// <param name="users">The user manager, for the users the kit resolves in.</param>
    /// <param name="moves">The kit's move-journal reader.</param>
    /// <param name="verifier">The kit's verify sweep, resolved when first needed.</param>
    /// <param name="detached">The kit's detached records, resolved when first needed.</param>
    /// <param name="activity">Jellyfin's Activity Log, or null where there is none.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">The lifecycle's clock (the kit's <c>Clock</c>).</param>
    /// <param name="detachedRetentionDays">The setting <c>DetachedRetentionDays</c>, read at every maintenance run;
    /// null keeps detached ratings live (0).</param>
    public RatingsLibraryConsumer(
        IServerApplicationHost applicationHost,
        IRatingsStore store,
        ILibraryManager library,
        IUserManager users,
        MoveJournalReader moves,
        Func<AttachedRecordVerifier> verifier,
        Func<DetachedRecords> detached,
        IActivityManager? activity,
        ILogger logger,
        TimeProvider? timeProvider = null,
        Func<int>? detachedRetentionDays = null)
        : base(applicationHost, logger, timeProvider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(moves);
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(detached);
        _store = store;
        _library = library;
        _users = users;
        _moves = moves;
        _verifier = verifier;
        _detached = detached;
        _activity = activity;
        _retentionDays = detachedRetentionDays ?? (static () => 0);
        _hook = RequestCatchUp;
        Filter = new LibraryChangeFilter
        {
            // The kinds members rate by default, the ones an admin may add (tracks, box sets, trailers), and the
            // containers whose removal takes rated items with them (series, seasons, albums: one event for the folder). A
            // removed music artist folder reaches RemovedFolders whatever the kinds, and the verify sweep; MusicArtist isn't
            // listed, so an artist by name that Jellyfin's own post-scan task deletes or creates never reaches this
            // consumer, and a rating an admin allowed on one is handled by the daily sweep.
            Kinds = new HashSet<BaseItemKind>
            {
                BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode, BaseItemKind.Video,
                BaseItemKind.MusicVideo, BaseItemKind.Trailer, BaseItemKind.MusicAlbum, BaseItemKind.Audio, BaseItemKind.Book,
                BaseItemKind.AudioBook, BaseItemKind.BoxSet
            },
        };
    }

    /// <inheritdoc />
    public string Name => StoreName;

    /// <inheritdoc />
    public LibraryChangeFilter Filter { get; }

    /// <inheritdoc />
    public bool IsReadOnly => _store.IsReadOnly;

    /// <summary>
    /// Gets User Ratings' relink policy: an Exact match, or exactly one Strong candidate; runtimes
    /// aren't looked at (they have no column). An Exact match whose strong ids contradict the rating's (another film put
    /// at the same path gets the same id back) is refused and left Ambiguous unless one Strong candidate is found
    /// (<see cref="RelinkPolicy.RefuseConflictingExact"/>).
    /// </summary>
    public RelinkPolicy RelinkPolicy { get; } = RelinkPolicy.Default with { RefuseConflictingExact = true };

    /// <summary>
    /// Gets how long detached ratings stay in the live table before the kit's archive takes them (the
    /// detached ratings' retention): the setting <c>DetachedRetentionDays</c> (90 by default, the age of core's
    /// <c>CleanupUserDataTask</c>), read at every run; 0 keeps them live, and a larger value than
    /// <see cref="MaxRetentionDays"/> is read as it. Never a delete: archived ratings are exported and still reattach when
    /// their item comes back. Held ratings are attached, so they are never archived.
    /// </summary>
    public int DetachedRetentionDays => Math.Clamp(_retentionDays(), 0, MaxRetentionDays);

    /// <inheritdoc />
    string ILibraryChangeConsumer.Name => ConsumerName;

    /// <summary>
    /// Gets the ratings' archive (the kit's <c>archive/userratings-archived.jsonl</c>), for the users' lifecycle
    /// (<see cref="RatingsUserDataOwner"/>).
    /// </summary>
    internal DetachedArchive Archive => _detached().ArchiveOf(this);

    /// <summary>Gets the snapshot folder, where a purge of the archive puts its copy first.</summary>
    internal string ArchiveSnapshotDirectory => _detached().SnapshotDirectory;

    /// <inheritdoc />
    protected override string ServiceName => "The ratings lifecycle";

    /// <summary>
    /// Completes a stored snapshot with the one captured when its item was removed (the kit's
    /// <see cref="ItemIdentity.Complete"/>), without the runtime (<see cref="Normalize"/>): a rating's reattach has the
    /// provider ids and path its item had last.
    /// </summary>
    /// <param name="stored">The rating's snapshot.</param>
    /// <param name="captured">The snapshot captured at removal, or null.</param>
    /// <returns>The completed snapshot; <paramref name="stored"/> when the capture is of another item or missing.</returns>
    public static IdentitySnapshot Complete(IdentitySnapshot stored, IdentitySnapshot? captured)
    {
        ArgumentNullException.ThrowIfNull(stored);
        if (captured is null || captured.ItemId != stored.ItemId)
        {
            return stored;
        }

        var completed = Normalize(ItemIdentity.Complete(stored, captured));
        return completed.Equals(stored) ? stored : completed;
    }

    /// <summary>
    /// Gets a snapshot as the store keeps it: without the runtime, which has no column, so a fresh capture compares
    /// equal to the stored row it came from (<see cref="IdentitySnapshot.Equals(IdentitySnapshot)"/> compares runtimes).
    /// </summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <returns>The snapshot without its runtime.</returns>
    public static IdentitySnapshot Normalize(IdentitySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.RunTimeTicks is null ? snapshot : snapshot with { RunTimeTicks = null };
    }

    /// <summary>
    /// Describes the lifecycle for Diagnostics (<c>Lifecycle</c>): the startup work (the catch-up, then one re-resolution of
    /// the detached ratings), the move-journal position and the hook's calls, the last catch-up and batch, the ratings held
    /// attached, why and since when (<c>HeldCheckedUtc</c>: when a verify sweep last looked at them, null when none has since
    /// the server started, so an empty list means "not checked yet"), the detached ratings by reason, and the Ambiguous
    /// banner's state.
    /// </summary>
    /// <returns>A plain dictionary; counts, ids, reasons and times only.</returns>
    public IDictionary<string, object?> Describe()
    {
        IDictionary<string, object?>? lastBatch;
        IDictionary<string, object?>? lastCatchUp;
        IDictionary<string, object?>? startupResolve;
        bool startupDone;
        lock (_statusLock)
        {
            lastBatch = _lastBatch;
            lastCatchUp = _lastCatchUp;
            startupResolve = _startupResolve;
            startupDone = _startupDone;
        }

        var described = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ReadOnly"] = IsReadOnly,
            ["StartupDone"] = startupDone,
            ["CatchUp"] = lastCatchUp,
            ["StartupResolve"] = startupResolve,
            ["LastBatch"] = lastBatch,
            ["Held"] = DescribeHeld(),
            ["HeldCheckedUtc"] = HeldCheckedUtc(),
            ["ArchiveSuperseded"] = DescribeArchiveSuperseded(),
            ["Failures"] = Failures
        };

        try
        {
            if (_store.IsReadOnly)
            {
                described["Journal"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["HookCalls"] = ItemMovedHookV1.Calls };
                return described;
            }

            var detached = _store.GetDetached();
            var byReason = RatingValues.DetachReason.All.Order(StringComparer.Ordinal)
                .ToDictionary(r => r, r => (object?)detached.Count(d => string.Equals(d.DetachReason, r, StringComparison.Ordinal)), StringComparer.Ordinal);
            described["Detached"] = byReason;
            described["Journal"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["JournalId"] = _store.GetMeta(MoveJournalIdKey),
                ["LastMoveSeq"] = ParseSeq(_store.GetMeta(LastMoveSeqKey)),
                ["HookCalls"] = ItemMovedHookV1.Calls
            };

            // The archive rewrites of deleted users that failed after their policy's commit: the daily
            // maintenance's ArchivePurges step runs them again.
            described["ArchivePurgesPending"] = RatingsUserDataOwner.PendingPurgesOf(_store.GetMeta(RatingsUserDataOwner.ArchivePurgesKey)).Count;

            // The ratings whose review a moderator or the member removed, whose archive lines are still to go.
            described["ArchiveIdPurgesPending"] = ArchivedLinePurges.PendingOf(_store.GetMeta(ArchivedLinePurges.Key)).Count;
            var count = detached.Count(d => string.Equals(d.DetachReason, RatingValues.DetachReason.Ambiguous, StringComparison.Ordinal));
            var since = ParseTime(_store.GetMeta(AmbiguousUtcKey));
            var seen = ParseTime(_store.GetMeta(AmbiguousSeenUtcKey));
            var banner = count > 0 && since is { } s && (seen is null || s > seen);
            described["Ambiguous"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Count"] = count,
                ["SinceUtc"] = since,
                ["SeenUtc"] = seen,
                ["Banner"] = banner,
                ["Message"] = banner ? AmbiguousBanner(count) : null
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            described["Error"] = ex.Message;
        }

        return described;
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        ItemMovedHookV1.Detach(_hook);
        _catchUpLock.Dispose();
        base.Dispose();
    }

    private static DateTime? ParseTime(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
            ? KitTime.ToUtc(time)
            : null;
    }

    // A Meta time as the store writes its times (round-trip, UTC), without naming RatingsSql: only the store's cores and
    // its writer may, since RatingsSql names SQLite types (PublicBoundaryTests).
    private static string FormatTime(DateTime utc)
        => KitTime.ToUtc(utc).ToString("O", CultureInfo.InvariantCulture);

    // The conflict rule: puts a rating on an item unless the member has another attached rating there; then the newer
    // UpdatedUtc stays attached (the one already there on a tie) and the older one is detached as Ambiguous. The rating's own
    // fields (stars, text, times, edit count) never change. Returns whether it moved.
    private static bool Attach(IRatingsWriter writer, RatingRecord row, Guid itemId, IdentitySnapshot identity, DateTime attachedUtc, DateTime now, WriteOutcome outcome)
    {
        var other = writer.GetAttached(row.UserId, itemId);
        if (other is not null && other.Id != row.Id)
        {
            if (row.UpdatedUtc > other.UpdatedUtc)
            {
                writer.Upsert(other with { DetachedUtc = now, DetachReason = RatingValues.DetachReason.Ambiguous });
                outcome.NewAmbiguous++;
                outcome.Conflicts.Add((other.Id, itemId, row.Id));
            }
            else
            {
                if (row.DetachReason != RatingValues.DetachReason.Ambiguous)
                {
                    writer.Upsert(row with { DetachedUtc = row.DetachedUtc ?? now, DetachReason = RatingValues.DetachReason.Ambiguous });
                    outcome.NewAmbiguous++;
                }

                outcome.Conflicts.Add((row.Id, itemId, other.Id));
                return false;
            }
        }

        writer.Upsert(row with { Identity = Normalize(identity with { ItemId = itemId }), DetachedUtc = null, DetachReason = null, AttachedUtc = attachedUtc });
        return true;
    }

    // Records when new Ambiguous rows were created (the banner's Meta.AmbiguousUtc), in the transaction that created them.
    private static T Ambiguous<T>(IRatingsWriter writer, T outcome, DateTime now)
        where T : WriteOutcome
    {
        if (outcome.NewAmbiguous > 0)
        {
            writer.SetMeta(AmbiguousUtcKey, FormatTime(now));
        }

        return outcome;
    }

    private static Dictionary<string, object?> Pass(string pass, DateTime started, string? skipped) => new(StringComparer.Ordinal)
    {
        ["Pass"] = pass,
        ["StartedUtc"] = started,
        ["Skipped"] = skipped
    };

    private DateTime Now() => TimeProvider.GetUtcNow().UtcDateTime;

    // The item, when the library still has it and every parent up its chain (the kit's
    // LibraryPresence): Jellyfin's cache can keep a deleted music artist folder's albums and tracks, which no query lists
    // (seen on 10.11; the walk is kept on 12.4).
    private BaseItem? Lookup(Guid id)
    {
        try
        {
            return LibraryPresence.Find(_library, id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NoteLookupFailure(ex);
            Logger.LogDebug(ex, "Could not look up item {ItemId} for the ratings' identity", id);
            return null;
        }
    }

    private IdentitySnapshot? CaptureOrNull(BaseItem item)
    {
        try
        {
            return Normalize(ItemIdentity.Capture(item, _library));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NoteLookupFailure(ex);
            Logger.LogDebug(ex, "Could not capture the identity of item {ItemId}", item.Id);
            return null;
        }
    }

    // The new Ambiguous rows a batch created, across its steps (and the verify sweep it awaited).
    private sealed class AmbiguousTally
    {
        private int _new;

        public int New => Volatile.Read(ref _new);

        public void Add(int count) => Interlocked.Add(ref _new, count);
    }

    // What one transaction did, logged after it committed.
    private class WriteOutcome
    {
        public List<(Guid RatingId, Guid FromItemId, Guid ToItemId, string Strength, string Source)> Moved { get; } = [];

        public List<(Guid RatingId, Guid ItemId, string Reason)> Detached { get; } = [];

        public List<(Guid LoserId, Guid ItemId, Guid WinnerId)> Conflicts { get; } = [];

        public List<(Guid RatingId, Guid ItemId, string Reason, List<Guid> Candidates)> Ambiguous { get; } = [];

        // The ratings that left their held items (moved, or left Ambiguous), each item unheld once none of its ratings is
        // left on it.
        public List<(Guid ItemId, Guid RatingId)> Unheld { get; } = [];

        public int Refreshed { get; set; }

        public int NewAmbiguous { get; set; }
    }
}
