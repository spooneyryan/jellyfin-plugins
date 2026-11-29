using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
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
/// The archive rewrites a policy leaves pending, and their retry.
/// </summary>
internal sealed partial class RatingsUserDataOwner
{
    /// <summary>
    /// Runs the archive rewrites the deleted-user policies left pending (<see cref="ArchivePurgesKey"/>): right after each
    /// policy's commit, and as the daily maintenance's <see cref="ArchivePurgesStep"/> for those that failed.
    /// Each takes the lines of its user (and for Delete of its rating ids) out of the archive, the earlier ones
    /// too, after a <c>user-deleted</c> copy; one done is cleared, one that fails stays and is logged.
    /// </summary>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>The step's report: <c>Pending</c>, <c>Done</c>, <c>Failed</c>, <c>Purged</c> (archived ratings deleted).</returns>
    public async Task<IDictionary<string, object?>> RunPendingPurgesAsync(CancellationToken cancellationToken)
    {
        var report = new Dictionary<string, object?>(StringComparer.Ordinal) { ["Pass"] = ArchivePurgesStep };
        if (_store.IsReadOnly)
        {
            report["Skipped"] = "ReadOnly";
            return report;
        }

        var pending = PendingPurgesOf(_store.GetMeta(ArchivePurgesKey));
        report["Pending"] = pending.Count;
        if (pending.Count == 0 || _lifecycle is null)
        {
            return report;
        }

        ArchiveAccess? access = null;
        try
        {
            var lifecycle = _lifecycle();
            access = new ArchiveAccess(lifecycle.Archive, lifecycle.ArchiveSnapshotDirectory);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The ratings' archive can't be reached, so {Count} archive rewrites of deleted users stay pending; the daily maintenance tries them again", pending.Count);
        }

        var done = new List<PendingPurge>();
        var purged = 0;
        foreach (var purge in access is null ? [] : pending)
        {
            try
            {
                var (count, copy) = access!.Archive.Purge(purge.Matches, access.SnapshotDirectory, SnapshotOperations.UserDeleted, includeHistory: true, keepWithin: PreOpKeepWithin);
                purged += count;
                done.Add(purge);
                if (copy is not null)
                {
                    _logger.LogInformation("Deleted user {UserId}: {Purged} archived ratings and their earlier lines left the archive, after the copy {Copy}", purge.UserId, count, copy);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Deleted user {UserId}: their lines couldn't be taken out of the ratings' archive; they count for nobody meanwhile, and the daily maintenance tries again", purge.UserId);
            }
        }

        if (done.Count > 0)
        {
            await _store.WriteAsync(
                w =>
                {
                    var left = PendingPurgesOf(w.GetMeta(ArchivePurgesKey)).Where(p => !done.Contains(p)).ToList();
                    w.SetMeta(ArchivePurgesKey, SerializePending(left));
                    return 0;
                },
                cancellationToken).ConfigureAwait(false);
            RatingsCheckpoint.RequestAfter(_store, _logger, "the archive rewrites of " + done.Count.ToString(CultureInfo.InvariantCulture) + " deleted users");
        }

        report["Done"] = done.Count;
        report["Failed"] = pending.Count - done.Count;
        report["Purged"] = purged;
        return report;
    }

    /// <summary>
    /// The archive rewrites pending in <c>Meta.ArchivePurgesPending</c>; none for an empty or unreadable value.
    /// </summary>
    /// <param name="json">The stored value.</param>
    /// <returns>The rewrites.</returns>
    internal static IReadOnlyList<PendingPurge> PendingPurgesOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<PendingPurge>>(json)?.Where(p => p.UserId != Guid.Empty).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // The user's archived ratings, but those a pending rewrite takes out: deleted (and tombstoned) already.
    private static List<ArchivedRecord> OfUser(ArchiveContents contents, Guid userId, IReadOnlyList<PendingPurge> pending)
        => contents.Records.Where(r => ArchivedUserIdOf(r) == userId && !pending.Any(p => p.Matches(r))).ToList();

    private static string SerializePending(IEnumerable<PendingPurge> pending) => JsonSerializer.Serialize(pending.ToList());

    // A rewrite recorded with those pending already: one per user, the ids merged, the former member kept.
    private static List<PendingPurge> WithPending(IReadOnlyList<PendingPurge> pending, Guid userId, IEnumerable<Guid> ids, Guid? keepUserId = null)
    {
        var merged = pending.Where(p => p.UserId == userId).SelectMany(p => p.Ids).Concat(ids).Distinct().Order().ToList();
        var keep = keepUserId ?? pending.Where(p => p.UserId == userId).Select(p => p.KeepUserId).FirstOrDefault(k => k is not null);
        return [.. pending.Where(p => p.UserId != userId), new PendingPurge(userId, merged, keep)];
    }

    /// <summary>
    /// An archive rewrite a deleted-user policy left to do after its commit (<see cref="ArchivePurgesKey"/>): the user's
    /// lines, and every line of the user's rating ids (Delete, and Anonymize too, but for the lines of the former
    /// member it re-appended, so a line under an id the member had before a remap goes).
    /// </summary>
    /// <param name="UserId">The deleted user.</param>
    /// <param name="Ids">The rating ids, live and archived; none for an Anonymize an older build recorded.</param>
    /// <param name="KeepUserId">Anonymize's former member, whose lines stay; null for Delete.</param>
    internal sealed record PendingPurge(Guid UserId, IReadOnlyList<Guid> Ids, Guid? KeepUserId = null)
    {
        /// <summary>
        /// Tells whether an archived line goes: one of the user's, or of one of the ids, unless it is the former member's.
        /// </summary>
        /// <param name="record">The archived record.</param>
        /// <returns>Whether it goes.</returns>
        public bool Matches(ArchivedRecord record)
            => (ArchivedUserIdOf(record) == UserId || (Ids.Count > 0 && Guid.TryParse(record.Id, out var id) && Ids.Contains(id)))
                && (KeepUserId is not { } keep || ArchivedUserIdOf(record) != keep);

        /// <inheritdoc />
        public bool Equals(PendingPurge? other) => other is not null && other.UserId == UserId && other.KeepUserId == KeepUserId && other.Ids.SequenceEqual(Ids);

        /// <inheritdoc />
        public override int GetHashCode() => UserId.GetHashCode();
    }
}
