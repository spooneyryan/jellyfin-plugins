using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Lifecycle;

/// <summary>
/// The ratings store as the kit's <see cref="IUserDataOwner"/>: the deleted-user policy
/// on Jellyfin's <c>UserDeletedEventArgs</c> and the admin's <i>Apply deleted-user policy</i>, the reconciler's counts and
/// names (it never changes a rating), and <i>Remap by name</i>, over the live table and
/// the kit's archive (<c>archive/userratings-archived.jsonl</c>) too.
/// </summary>
/// <remarks>
/// <para><b>Only an explicit deletion changes ratings</b> (the kit calls <see cref="HandleUserDeletedAsync"/> only then,
/// after a <c>user-deleted</c> or <c>apply-policy</c> pre-operation snapshot of the database, <see cref="SnapshotBeforeAsync"/>,
/// taken only when the policy changes a rating, <see cref="WouldChangeRecords"/>). Each policy is one unit of work over
/// every rating of the id, attached, detached and archived, with one moderation-log row that counts them
/// (<c>{"Ratings","Reviews","Detached","Archived"}</c>, the live ones and the archived ones) and holds no text:
/// <see cref="DeletedUserPolicy.Delete"/> deletes them with <c>UserDeleted</c> tombstones (so an import never brings them
/// back), the archived ones too, whose lines leave the archive file (rewritten, the earlier lines of the user's ratings with
/// it, after a <c>user-deleted</c> copy), and logs <c>UserDeleted</c>; <see cref="DeletedUserPolicy.Anonymize"/> adds a
/// <c>FormerUsers</c> row (a new random id, "Former member", then "Former member 2" …, the lowest number free) and re-keys
/// the ratings to it, the archived ones re-appended under it (the later line supersedes the earlier), so they come back as
/// the former member's when their items do, and logs <c>UserAnonymized</c>; the ratings count and show as that name.
/// <see cref="DeletedUserPolicy.KeepAsOrphan"/> changes no rating (they count nowhere and show only to moderation) and logs
/// <c>UserOrphaned</c> once: applied again, it writes nothing, whatever was logged about the user in between. Delete and
/// Anonymize forget the user's name in <see cref="KnownUsers"/>; KeepAsOrphan keeps it, the only link back. A policy or a
/// remap that would change the archive while it can't be read is refused (503) before anything is written.</para>
/// <para><b>The archive's rewrite runs after the commit</b>: the unit of work records it in
/// <c>Meta.ArchivePurgesPending</c> (<see cref="ArchivePurgesKey"/>; the user, and the ids of every rating of the user, live
/// and archived, so lines of a rating that once had another id of the member's, a remap's, go too, for Anonymize
/// too), so the tombstones always exist first; then the archive is rewritten without those lines
/// (Delete), or without them but for the former member's re-appended ones (Anonymize), after a <c>user-deleted</c> copy,
/// and the record is cleared. One that fails stays
/// pending: the daily maintenance's <see cref="ArchivePurgesStep"/> runs it again, Diagnostics (<c>Lifecycle</c>,
/// <c>ArchivePurgesPending</c>) counts it, and meanwhile the archived ratings it names count for nobody and never come back
/// (their ids are tombstoned). Every policy that changed something then asks for a checkpoint of the database's write-ahead
/// log (<see cref="RatingsCheckpoint"/>, in the background), so once it is done no earlier version of a deleted review's page
/// stays in the <c>-wal</c>.</para>
/// <para><b>The reconciler</b> sees every stored user id except the former members' (<see cref="CountRecordsByUser"/>: the
/// store's <c>GROUP BY UserId</c> and the archived ratings' members, kept in memory until the next write or archive change),
/// so the daily maintenance's Users step marks unknown ids as orphans and never touches a former member or a rating, a
/// member whose only ratings are archived is still counted (and marked deleted when deleted), and the names of such ids are
/// kept. While the archive can't be read the counts throw (503), never leaving the archived
/// ratings out: the kit then skips this owner and keeps its marks and names.</para>
/// <para><b>Remap by name</b> (<see cref="RemapUsersAsync"/>) gives an old id's ratings to the new one, its archived ones
/// re-appended under the new id. Where the new id already has an attached rating of the same item, the relink's conflict
/// rule applies: the newer <c>UpdatedUtc</c> stays attached (the one already there on a tie) and the older is detached as
/// <c>Ambiguous</c>, which raises the dashboard's banner and writes the Activity Log entry a
/// batch writes; each old id gets a <c>UserRemapped</c> moderation-log row (ids and counts only). A former member's ratings
/// are never remapped.</para>
/// <para><b>Snapshots</b>: the newest pre-operation snapshot is reused while the store's
/// generation is the one it was taken at, so a burst of operations that changed nothing in between takes one.</para>
/// <para><b>Names</b> (<see cref="KnownUsers"/>): the last seen name of each stored id, in <c>Meta.KnownUsers</c>
/// as the kit's JSON. A member's write records the member's name (<see cref="RecordName"/>), and the reconciler refreshes
/// them (<see cref="RefreshKnownUsersAsync"/>, writing only when one changed).</para>
/// <para>While the store is read-only the kit leaves the owner alone (<see cref="IsReadOnly"/>), and every method that writes
/// checks it again and refuses (a store that turned read-only is a failure, never "done"). Logs name users and ratings by id
/// and count them; names and review text never reach the log.</para>
/// </remarks>
internal sealed partial class RatingsUserDataOwner : IUserDataOwner
{
    /// <summary>The <c>Meta</c> key of the last seen names (<see cref="KnownUsers"/>).</summary>
    public const string KnownUsersKey = "KnownUsers";

    /// <summary>The name a former member's ratings show; the second is "Former member 2", and so on.</summary>
    public const string FormerMemberName = "Former member";

    /// <summary>The 503 of a policy or remap that would change the archive while it can't be read: nothing was written.</summary>
    public const string ArchiveUnavailableMessage = "The ratings' archive can't be read or written now, so nothing was changed. The plugin's Diagnostics (Detached) say why; try again once it can be.";

    /// <summary>
    /// The <c>Meta</c> key of the archive rewrites a deleted-user policy left to do after its commit: a JSON
    /// array of <c>{"UserId", "Ids"}</c>, empty when none is pending.
    /// </summary>
    public const string ArchivePurgesKey = "ArchivePurgesPending";

    /// <summary>The daily maintenance's step that runs the archive rewrites left pending (<see cref="RunPendingPurgesAsync"/>).</summary>
    public const string ArchivePurgesStep = "ArchivePurges";

    /// <summary>
    /// How long the pre-operation snapshots of the database, and the archive's copies, are kept (the
    /// kit's <c>keepWithin</c>, up to its 50): none older, the newest five neither, and the daily
    /// snapshot deletes them once older.
    /// </summary>
    public static readonly TimeSpan PreOpKeepWithin = TimeSpan.FromDays(7);

    private static readonly AsyncLocal<UsersTally?> CurrentTally = new();

    private readonly IRatingsStore _store;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Func<RatingsLibraryConsumer>? _lifecycle;
    private readonly Lock _lock = new();
    private Cached? _cached;
    private (long Generation, string Path)? _lastSnapshot;

    /// <summary>
    /// Initializes a new instance of the <see cref="RatingsUserDataOwner"/> class.
    /// </summary>
    /// <param name="store">The ratings store.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">The clock; the system clock by default.</param>
    /// <param name="lifecycle">The ratings lifecycle, resolved when first needed, for its archive and its Activity Log entry;
    /// null leaves the archive out (tests of the live table only).</param>
    public RatingsUserDataOwner(IRatingsStore store, ILogger logger, TimeProvider? timeProvider = null, Func<RatingsLibraryConsumer>? lifecycle = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lifecycle = lifecycle;
    }

    /// <inheritdoc />
    public string Name => RatingsLibraryConsumer.StoreName;

    /// <inheritdoc />
    public bool IsReadOnly => _store.IsReadOnly;

    /// <inheritdoc />
    public IReadOnlyDictionary<Guid, int> CountRecordsByUser() => Current().Counts;

    /// <summary>
    /// Starts counting what the policies and remaps of this asynchronous flow do beyond the kit's report (the archived
    /// ratings, the Ambiguous rows a remap made), for the admin's routes to answer with.
    /// </summary>
    /// <returns>The tally, filled as the kit calls this owner.</returns>
    public static UsersTally BeginTally()
    {
        var tally = new UsersTally();
        CurrentTally.Value = tally;
        return tally;
    }

    /// <summary>
    /// The member an archived rating belongs to: its record's <c>UserId</c> (a former member's too), or the archive line's.
    /// </summary>
    /// <param name="record">The archived record.</param>
    /// <returns>The member, or null.</returns>
    public static Guid? ArchivedUserIdOf(ArchivedRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Record.TryGetPropertyValue("UserId", out var node) && node is JsonValue value)
        {
            if (value.TryGetValue<Guid>(out var id) || (value.TryGetValue<string>(out var text) && Guid.TryParse(text, out id)))
            {
                return id == Guid.Empty ? null : id;
            }
        }

        return record.UserId;
    }

    /// <inheritdoc />
    /// <remarks>The newest pre-operation snapshot this owner took is reused while the store's generation is the one it was
    /// taken at (nothing was written since), so a burst takes one where it can.</remarks>
    public async Task<string?> SnapshotBeforeAsync(string operation, CancellationToken cancellationToken)
    {
        var generation = _store.Generation;
        lock (_lock)
        {
            if (_lastSnapshot is { } last && last.Generation == generation && File.Exists(last.Path))
            {
                _logger.LogDebug("Nothing was written since the pre-operation snapshot {Snapshot}; it is the one before {Operation} too", Path.GetFileName(last.Path), operation);
                return Path.GetFileName(last.Path);
            }
        }

        if (await _store.PreOpSnapshotAsync(operation, cancellationToken).ConfigureAwait(false) is not { } path)
        {
            return null;
        }

        lock (_lock)
        {
            _lastSnapshot = (generation, path);
        }

        return Path.GetFileName(path);
    }

    /// <inheritdoc />
    /// <remarks>Only <see cref="DeletedUserPolicy.Delete"/> and <see cref="DeletedUserPolicy.Anonymize"/> change ratings, and
    /// only of a user who still has some (live or archived) that isn't a former member.</remarks>
    public bool WouldChangeRecords(Guid userId, DeletedUserPolicy policy)
        => policy is DeletedUserPolicy.Delete or DeletedUserPolicy.Anonymize && Current().Counts.ContainsKey(userId);

    // The archive's write inside a unit of work: one that fails is a 503, and the transaction rolls back.
    private static void WriteArchive(Action write)
    {
        try
        {
            write();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PluginException(PluginErrorKind.Unavailable, ArchiveUnavailableMessage, ex);
        }
    }

    // A Meta time as the store writes its times (round-trip, UTC), without naming RatingsSql (PublicBoundaryTests).
    private static string FormatTime(DateTime utc)
        => KitTime.ToUtc(utc).ToString("O", CultureInfo.InvariantCulture);

    // The archive for a policy or a remap that changes it, read as it is now; null without the lifecycle (tests of the live
    // table). One that can't be reached or read refuses the operation before anything is written (503, fail closed).
    private ArchiveAccess? ArchiveToWrite()
    {
        if (_lifecycle is null)
        {
            return null;
        }

        ArchiveAccess access;
        try
        {
            var lifecycle = _lifecycle();
            access = new ArchiveAccess(lifecycle.Archive, lifecycle.ArchiveSnapshotDirectory);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PluginException)
        {
            _logger.LogError(ex, "The ratings' archive can't be reached, so a deleted-user policy or a remap was refused");
            throw new PluginException(PluginErrorKind.Unavailable, ArchiveUnavailableMessage, ex);
        }

        if (access.Archive.Read().Problem is { } problem)
        {
            _logger.LogWarning("The ratings' archive can't be read, so a deleted-user policy or a remap was refused: {Problem}", problem);
            throw PluginException.Unavailable(ArchiveUnavailableMessage);
        }

        return access;
    }

    // The archive for KeepAsOrphan, which only counts it: null when it can't be read.
    private ArchiveAccess? TryArchive()
    {
        try
        {
            return ArchiveToWrite();
        }
        catch (PluginException)
        {
            return null;
        }
    }

    // The archived ratings as they are now, for the counts: none without the lifecycle (tests of the live table). While the
    // archive can't be reached or read, a 503: counts without its ratings would let the
    // reconciler drop the names of members whose only ratings are archived, so the kit skips this owner instead.
    private ArchiveContents ArchiveForCounts()
    {
        if (_lifecycle is null)
        {
            return ArchiveContents.Empty;
        }

        ArchiveContents contents;
        try
        {
            contents = _lifecycle().Archive.Read();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "The ratings' archive can't be reached for the users' counts");
            throw new PluginException(PluginErrorKind.Unavailable, ArchiveUnavailableMessage, ex);
        }

        if (contents.Problem is { } problem)
        {
            _logger.LogDebug("The ratings' archive can't be read for the users' counts: {Problem}", problem);
            throw PluginException.Unavailable(ArchiveUnavailableMessage);
        }

        return contents;
    }

    // The counts and names as of the store's generation and the archive's contents: read again only after a write, a
    // restore, a recovery or an archive change, so the reconciler's and Diagnostics' calls cost no query in between (the kit
    // asks for memory reads; the archive caches its contents by the file's length and time).
    private Cached Current()
    {
        var generation = _store.Generation;
        var archive = ArchiveForCounts();
        lock (_lock)
        {
            if (_cached is { } cached && cached.Generation == generation && ReferenceEquals(cached.Archive, archive))
            {
                return cached;
            }
        }

        var counts = new Dictionary<Guid, int>(_store.CountByUser());
        if (archive.Records.Count > 0)
        {
            var formers = _store.GetFormerUsers();
            var pending = PendingPurgesOf(_store.GetMeta(ArchivePurgesKey));
            foreach (var record in archive.Records)
            {
                if (ArchivedUserIdOf(record) is { } id && !formers.ContainsKey(id) && !pending.Any(p => p.Matches(record)))
                {
                    counts[id] = counts.GetValueOrDefault(id) + 1;
                }
            }
        }

        var fresh = new Cached(generation, archive, counts, Parse(_store.GetMeta(KnownUsersKey)));
        lock (_lock)
        {
            _cached = fresh;
        }

        return fresh;
    }

    /// <summary>What the policies and remaps of one admin request did beyond the kit's report (<see cref="BeginTally"/>).</summary>
    internal sealed class UsersTally
    {
        /// <summary>Gets or sets the archived ratings deleted, anonymized or remapped.</summary>
        public int Archived { get; set; }

        /// <summary>Gets or sets the Ambiguous rows a remap made.</summary>
        public int Ambiguous { get; set; }
    }

    private sealed record Cached(long Generation, ArchiveContents Archive, IReadOnlyDictionary<Guid, int> Counts, KnownUsers Names);

    private sealed record ArchiveAccess(DetachedArchive Archive, string SnapshotDirectory);
}
