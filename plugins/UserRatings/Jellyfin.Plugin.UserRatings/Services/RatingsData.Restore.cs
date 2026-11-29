using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.UserRatings.Api.Models;
using Jellyfin.Plugin.UserRatings.Configuration;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Import;
using Jellyfin.Plugin.UserRatings.Lifecycle;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Services;

/// <summary>
/// The snapshots, Restore with its rule that keeps this server's own deletions, and Start empty.
/// </summary>
internal sealed partial class RatingsData
{
    /// <summary>
    /// Lists the snapshots and the database's integrity, for the Data tab (<c>GET Admin/Snapshots</c>). The Data tab takes its
    /// 403 for an admin without every library as the sign to hide export, import and restore.
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <returns>The snapshots, newest first, and the integrity.</returns>
    public IDictionary<string, object?> Snapshots(Guid? adminId)
    {
        RequireAllLibraries(adminId, "A snapshot");
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Snapshots"] = _store.ListSnapshots().Select(s => s.ToDictionary()).ToList(),
            ["Integrity"] = _store.DescribeIntegrity()
        };
    }

    /// <summary>
    /// Restores a snapshot (<c>POST Admin/Snapshots/Restore</c>), then puts back the archive's copy of a pre-operation
    /// snapshot's operation, queues the verify sweep and asks for the checkpoint.
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="name">The snapshot's file name.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer.</param>
    /// <returns>What was restored.</returns>
    public async Task<IDictionary<string, object?>> RestoreAsync(Guid? adminId, string? name, CancellationToken cancellationToken)
    {
        RequireAllLibraries(adminId, "A restore");
        if (string.IsNullOrWhiteSpace(name))
        {
            throw PluginException.Invalid("Name the snapshot to restore.");
        }

        // The whole restore holds the runner: no export or import starts while it runs, and it
        // waits for none. The name is looked up as the kit finds it, trimmed and ignoring case.
        using var hold = _jobs.Hold("restore");
        var started = _clock.GetTimestamp();
        var trimmed = name.Trim();
        var info = _store.ListSnapshots().FirstOrDefault(s => string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        var result = await _store.RestoreSnapshotAsync(trimmed, cancellationToken).ConfigureAwait(false);
        string? archiveFrom = null;
        string? archiveError = null;
        bool? archiveRestored = null;
        if (info is { Kind: SnapshotKind.PreOp, Operation: { } operation })
        {
            try
            {
                archiveFrom = RestoreArchiveCopy(operation, info.Utc);
                archiveRestored = archiveFrom is not null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The archive is as it was (RestoreFrom writes beside it); the answer says so.
                _logger.LogError(ex, "Restore: {Snapshot} is back, but the archive's copy of its operation couldn't be put back", info.Name);
                archiveError = ex.Message;
                archiveRestored = false;
            }
        }

        // Everything since the snapshot is undone, except this server's own deletions: what its own safety snapshot, the ratings just before it, had deleted here stays deleted;
        // what an import did since, its deletions too, is undone.
        var kept = await KeepDeletionsAsync(result.SafetySnapshot, info?.Name ?? trimmed, info?.Utc ?? DateTime.MinValue).ConfigureAwait(false);

        // The restored pages replaced the live ones; the checkpoint takes the earlier ones out of the -wal too.
        RatingsCheckpoint.RequestAfter(_store, _logger, "the restore of " + (info?.Name ?? trimmed));
        _verifier?.Invoke().Queue(VerifySweepReason.DataRestored);
        try
        {
            await _store.WriteAsync(
                w => w.AppendModerationLog(new ModerationLogRecord
                {
                    AtUtc = _clock.GetUtcNow().UtcDateTime,
                    ActorUserId = adminId,
                    Action = RatingValues.ModerationAction.RestoreSnapshot,
                    Details = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["Snapshot"] = info?.Name ?? trimmed,
                        ["Archive"] = archiveFrom,
                        ["DeletionsKept"] = kept.Deletions,
                        ["ReviewRemovalsKept"] = kept.Reviews,
                        ["FormerMembersKept"] = kept.FormerMembers,
                        ["KeptOnly"] = RatingValues.DeletionOrigin.Local,
                        ["ImportDeletionsUndone"] = kept.ImportDeletionsUndone,
                        ["ImportFormerMembersUndone"] = kept.ImportFormerMembersUndone,
                        ["LedgerLinksKept"] = kept.LedgerLinks,
                        ["DeletionsError"] = kept.Error
                    })
                }),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (PluginException ex)
        {
            _logger.LogWarning(ex, "Restore: {Snapshot} is back, but its moderation-log row couldn't be written", info?.Name ?? trimmed);
        }

        _logger.LogInformation(
            "Restore: {Snapshot} restored (safety snapshot {Safety}, archive copy {Archive}, this server's deletions kept {Deletions}, review removals kept {Reviews}, an import's deletions undone {ImportDeletions}) by {Actor} in {ElapsedMs} ms",
            info?.Name ?? trimmed,
            result.SafetySnapshot ?? "none",
            archiveFrom ?? "none",
            kept.Deletions,
            kept.Reviews,
            kept.ImportDeletionsUndone,
            AdminActor.Of(adminId),
            (long)_clock.GetElapsedTime(started).TotalMilliseconds);
        var answer = result.ToDictionary();
        answer["ArchiveRestoredFrom"] = archiveFrom;
        answer["ArchiveRestored"] = archiveRestored;
        answer["ArchiveError"] = archiveError;
        answer["DeletionsKept"] = kept.Deletions;
        answer["ReviewRemovalsKept"] = kept.Reviews;
        answer["FormerMembersKept"] = kept.FormerMembers;
        answer["ImportDeletionsUndone"] = kept.ImportDeletionsUndone;
        answer["ImportFormerMembersUndone"] = kept.ImportFormerMembersUndone;
        answer["DeletionsError"] = kept.Error;
        return answer;
    }

    /// <summary>
    /// Starts the ratings empty (<c>POST Admin/Data/StartEmpty</c>), as only an admin can choose,
    /// while the database is damaged: when no snapshot passes its check, or the admin would rather not go back to one. The
    /// damaged database is moved to a quarantine folder (kept), a new empty one takes its place, every snapshot is kept
    /// until one of them is restored, and the archive is left as it is. The runner is held as for a restore; a
    /// <c>StartEmpty</c> row is the new database's first moderation-log row.
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer.</param>
    /// <returns>The kit's recovery, with <c>StartedEmpty</c>.</returns>
    /// <exception cref="PluginException">403 an admin without every library; 409 a job is running, or the database isn't
    /// damaged (restore a snapshot instead); 503 as the kit's recovery.</exception>
    public async Task<IDictionary<string, object?>> StartEmptyAsync(Guid? adminId, CancellationToken cancellationToken)
    {
        RequireAllLibraries(adminId, "Starting empty");
        using var hold = _jobs.Hold("start empty");
        var reason = _store.StatusMessage;
        var recovery = await _store.StartEmptyAsync(cancellationToken).ConfigureAwait(false);
        var quarantine = recovery.QuarantineFolder is null ? null : Path.GetFileName(recovery.QuarantineFolder);
        _logger.LogWarning(
            "An admin ({AdminId}) started the ratings empty while the database was damaged ({Reason}); kept: {Quarantine} and every snapshot",
            AdminActor.Of(adminId),
            reason ?? "no message",
            quarantine ?? "nothing moved aside");
        _verifier?.Invoke().Queue(VerifySweepReason.DataRestored);
        try
        {
            await _store.WriteAsync(
                w => w.AppendModerationLog(new ModerationLogRecord
                {
                    AtUtc = _clock.GetUtcNow().UtcDateTime,
                    ActorUserId = adminId,
                    Action = RatingValues.ModerationAction.StartEmpty,
                    Details = JsonSerializer.Serialize(new Dictionary<string, object?> { ["QuarantineFolder"] = quarantine })
                }),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (PluginException ex)
        {
            _logger.LogWarning(ex, "Start empty: the ratings are empty, but the moderation-log row couldn't be written");
        }

        var answer = recovery.ToDictionary();
        answer["StartedEmpty"] = true;
        answer["QuarantineFolder"] = quarantine;
        return answer;
    }

    private string? RestoreArchiveCopy(string operation, DateTime snapshotUtc)
    {
        var detached = _detached();
        var archive = detached.ArchiveOf(_owner());
        var copy = SnapshotRotation.ListPreOp(detached.SnapshotDirectory, archive.SnapshotName, DetachedArchiveExtension)
            .Where(c => string.Equals(c.Operation, operation, StringComparison.OrdinalIgnoreCase) && c.Utc >= snapshotUtc.AddSeconds(-1) && c.Utc <= snapshotUtc.AddMinutes(10))
            .OrderBy(c => c.Utc)
            .FirstOrDefault();
        if (copy is null)
        {
            return null;
        }

        // Under the archive's lock; the archive as it is now becomes the restore's own copy
        // (kept 7 days, as every pre-operation copy).
        archive.RestoreFrom(copy.Path, detached.SnapshotDirectory);
        return copy.Name;
    }

    // What a restore keeps of the state it replaced. The snapshot comes back whole; then only this server's own deletions made after it are applied again,
    // from the restore's own safety snapshot (the ratings just before it): a rating its member, a moderator, the deleted-user
    // policy or a Purge deleted is deleted again with its tombstone (never over a row the snapshot holds with a newer time),
    // and the ledger's links to it come back with it; a review a moderator removed is removed again, from the
    // RemoveText and RemoveEntry rows written after the snapshot, whatever the member wrote since, and one its member
    // removed too, unless an import set the rating since; a member deleted here and made a former member stays one. An
    // import's tombstones, deletions and former members are part of that import (their Origin): restoring its snapshot, or an
    // earlier one, undoes them with the rest of it. The archive's lines of what is deleted or removed again go too.
    // Without a safety snapshot (the damaged database's restore), or after a Start empty since the snapshot, the deletions
    // made in between can't be told: the answer says so.
    private async Task<KeptDeletions> KeepDeletionsAsync(string? safety, string restored, DateTime restoredUtc)
    {
        if (safety is null)
        {
            return KeptDeletions.Failed("The database was restored without a snapshot of it first (it was damaged), so deletions made since " + restored + " can't be told; they are back.");
        }

        try
        {
            var before = _store.ReadPreOpSnapshotTables(safety);
            var view = _archivedLines.Look();
            var kept = await _store.WriteAsync(w => KeepDeletions(w, before, restoredUtc, view), CancellationToken.None).ConfigureAwait(false);
            await _archivedLines.RunAfterCommitAsync(kept.Purges, "the deletions that the restore of " + restored + " re-applied").ConfigureAwait(false);

            if (kept.StartedEmptyUtc is { } emptied)
            {
                // The deletions made between the snapshot and the Start empty were in the database it quarantined.
                kept = kept with
                {
                    Error = string.Create(
                        CultureInfo.InvariantCulture,
                        $"The ratings were started empty at {emptied:yyyy-MM-dd HH:mm} UTC, after {restored} was taken, so deletions made between the two can't be told; they may be back. Deletions made since the start empty stay deleted.")
                };
            }

            return kept;
        }
        catch (PluginException ex)
        {
            _logger.LogError(ex, "Restore: {Snapshot} is back, but the deletions made since couldn't be applied again from {Safety}", restored, safety);
            return KeptDeletions.Failed("The deletions made since " + restored + " couldn't be applied again (" + ex.Message + "); restore " + safety + " to go back to the ratings as they were before the restore.");
        }
    }

    // Under the writer lock: the restored ratings are the live ones (w), the state the restore replaced is before.
    private static KeptDeletions KeepDeletions(IRatingsWriter w, RatingsTables before, DateTime restoredUtc, ArchivedLinePurges.ArchiveView view)
    {
        var ids = new List<Guid>();
        var beforeRatings = before.Ratings.ToDictionary(r => r.Id);

        // This server's own deletions since the snapshot; an import's are undone with the import.
        int deleted = 0, importUndone = 0;
        foreach (var t in before.Tombstones)
        {
            if (w.HasTombstone(t.RatingId))
            {
                continue;
            }

            if (!RatingValues.DeletionOrigin.IsLocal(t.Origin))
            {
                importUndone++;
                continue;
            }

            if (w.Get(t.RatingId) is { } row)
            {
                if (row.UpdatedUtc > t.DeletedUtc)
                {
                    // The snapshot holds the rating as it was after that deletion: it isn't deleted over it.
                    continue;
                }

                w.Delete(row.Id, t.DeletedBy, t.DeletedUtc);
            }
            else
            {
                // Also a rating made and deleted since the snapshot: its tombstone stays, so no file brings it back.
                w.AddTombstone(t.RatingId, t.UserId, t.ItemId, t.DeletedBy, t.DeletedUtc);
            }

            ids.Add(t.RatingId);
            deleted++;
        }

        // The ledger's links to a deleted rating: the next import of a file holding the rating it maps finds it deleted.
        var links = 0;
        foreach (var entry in before.ImportLedger)
        {
            if (!entry.RatingIds.Any(w.HasTombstone))
            {
                continue;
            }

            var now = w.GetImport(entry.Source, entry.SourceKey);
            if (now is null)
            {
                w.RecordImport(entry);
                links++;
            }
            else if (entry.RatingIds.Except(now.RatingIds).ToList() is { Count: > 0 } missing)
            {
                w.RecordImport(now with { RatingIds = [.. now.RatingIds, .. missing] });
                links++;
            }
        }

        // Former members made here since (the deleted-user policy); an import's go with it.
        var restoredFormer = w.GetFormerUsers();
        var localFormer = new HashSet<Guid>();
        int formerKept = 0, formerUndone = 0;
        foreach (var f in before.FormerUsers)
        {
            if (!RatingValues.DeletionOrigin.IsLocal(f.Origin))
            {
                formerUndone += restoredFormer.ContainsKey(f.Id) ? 0 : 1;
                continue;
            }

            localFormer.Add(f.Id);
            if (!restoredFormer.ContainsKey(f.Id))
            {
                w.AddFormerUserIfAbsent(f);
                formerKept++;
            }
        }

        // The moderation log rows written after the snapshot: those the restored log doesn't hold, by id, time, action and
        // rating (a restore rewinds the ids). After a Replace the log before it is the file's, so only the rows after the
        // last Replace are this server's own.
        var restoredLog = w.GetModerationLogKeys().Select(LogKey).ToHashSet();
        var since = before.ModerationLog.Where(l => !restoredLog.Contains(LogKey(l))).ToList();
        // A Replace of this server's own export (OwnServer) brings back this
        // server's own log, so its rows before it stay this server's.
        var lastReplace = before.ModerationLog
            .Where(l => l.Action == RatingValues.ModerationAction.ImportEnvelope && l.Details is { } d && d.Contains("\"Mode\":\"Replace\"", StringComparison.Ordinal) && !IsOwnServerImport(l))
            .Select(l => l.Id)
            .DefaultIfEmpty(0)
            .Max();
        // A Start empty made here after the snapshot: not one an imported log holds from before it (a Replace's
        // file with an old StartEmpty row mustn't make the restore say deletions may be back).
        DateTime? startedEmpty = since
            .Where(l => l.Action == RatingValues.ModerationAction.StartEmpty && l.AtUtc >= restoredUtc && l.Id > lastReplace)
            .Select(l => (DateTime?)l.AtUtc)
            .Max();

        // A review a moderator removed since is removed again, at the latest removal's time.
        var cleared = 0;
        var removedReviews = new HashSet<Guid>();
        var removals = since
            .Where(l => l.Id > lastReplace && l.RatingId is not null && (l.Action == RatingValues.ModerationAction.RemoveText || l.Action == RatingValues.ModerationAction.RemoveEntry))
            .GroupBy(l => l.RatingId!.Value);
        foreach (var removal in removals)
        {
            var at = removal.Max(l => l.AtUtc);
            removedReviews.Add(removal.Key);
            if (RemoveReviewAgain(w, removal.Key, beforeRatings.GetValueOrDefault(removal.Key), at))
            {
                ids.Add(removal.Key);
                cleared++;
            }
        }

        // A review its member removed since (no log row: the rating just before the restore has none), unless an import set
        // that rating after the snapshot (its ledger row, imported since, with the rating's time): the import is undone.
        // Not an import of this server's own export: its rows are this server's, and a member's change since stays theirs.
        var ownImports = before.ModerationLog.Where(IsOwnServerImport).Select(l => l.AtUtc).ToHashSet();
        var importedSince = before.ImportLedger
            .Where(e => e.ImportedUtc >= restoredUtc && !ownImports.Contains(e.ImportedUtc))
            .SelectMany(e => e.RatingIds.Select(id => (id, ImportTimes.Written(e))))
            .ToHashSet();
        foreach (var then in before.Ratings)
        {
            if (w.Get(then.Id) is not { } now)
            {
                continue;
            }

            // Its member was deleted since, and the rating kept as a former member's: first, whatever else applies (so a
            // member who cleared a review, then was deleted, doesn't stay under their own id).
            if (localFormer.Contains(then.UserId) && now.UserId != then.UserId)
            {
                w.Upsert(now with { UserId = then.UserId });
                now = w.Get(then.Id)!;
            }

            if (then.ReviewText is null && now.ReviewText is not null && !removedReviews.Contains(then.Id) && !importedSince.Contains((then.Id, then.UpdatedUtc)))
            {
                if (RemoveReviewAgain(w, then.Id, then, then.UpdatedUtc))
                {
                    ids.Add(then.Id);
                    cleared++;
                }
            }
        }

        var purges = ArchivedLinePurges.Record(w, view, ids);
        return new KeptDeletions(deleted, cleared, formerKept, importUndone, formerUndone, links, null, purges, startedEmpty);
    }

    // Removes the review of a restored rating again, as Remove text does: a rating that keeps its stars loses only the
    // review; one with only its review keeps the stars it had just before the restore, or is deleted when it had none
    // (Remove text deletes such a row). A review written after the removal (the snapshot's, by its time) stays.
    private static bool RemoveReviewAgain(IRatingsWriter w, Guid id, RatingRecord? before, DateTime at)
    {
        if (w.Get(id) is not { ReviewText: not null } now || (now.ReviewUpdatedUtc is { } wrote && wrote > at))
        {
            return false;
        }

        if (now.Stars2 is not null)
        {
            w.Upsert(now with { ReviewText = null, IsSpoiler = false, ReviewUpdatedUtc = null, EditCount = 0, UpdatedUtc = now.UpdatedUtc > at ? now.UpdatedUtc : at });
        }
        else if (before is { Stars2: not null })
        {
            w.Upsert(before with { ReviewText = null, IsSpoiler = false, ReviewUpdatedUtc = null, EditCount = 0 });
        }
        else
        {
            w.Delete(id, RatingValues.DeletedBy.Moderator, at);
        }

        return true;
    }

    // An envelope import's log row that says the file was this server's own export (its ledger rows have its time).
    private static bool IsOwnServerImport(ModerationLogRecord row)
        => row.Action == RatingValues.ModerationAction.ImportEnvelope && row.Details is { } d && d.Contains("\"OwnServer\":true", StringComparison.Ordinal);

    private static (long Id, DateTime AtUtc, string Action, Guid? RatingId) LogKey(ModerationLogRecord row) => (row.Id, row.AtUtc, row.Action, row.RatingId);

    // What a restore kept (null when it couldn't tell), what it undid of the imports since, and why it couldn't tell.
    private sealed record KeptDeletions(int? Deletions, int? Reviews, int? FormerMembers, int? ImportDeletionsUndone, int? ImportFormerMembersUndone, int? LedgerLinks, string? Error, int Purges = 0, DateTime? StartedEmptyUtc = null)
    {
        public static KeptDeletions Failed(string error) => new(null, null, null, null, null, null, error);
    }
}
