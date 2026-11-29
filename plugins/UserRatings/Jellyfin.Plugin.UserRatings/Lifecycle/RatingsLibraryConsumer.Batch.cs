using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Lifecycle;

/// <summary>
/// The library-change consumer: a batch's Removed, the verify sweep, Updated and Added steps.
/// </summary>
internal sealed partial class RatingsLibraryConsumer
{
    /// <inheritdoc />
    public async Task HandleAsync(LibraryChangeBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (_store.IsReadOnly)
        {
            return;
        }

        var started = Now();
        var summary = Pass("Batch", started, null);
        summary["FullPass"] = batch.FullPass;
        summary["AfterFullPass"] = batch.AfterFullPass;
        summary["Added"] = batch.Added.Count;
        summary["Updated"] = batch.Updated.Count;
        summary["Removed"] = batch.Removed.Count;
        summary["RemovedFolders"] = batch.RemovedFolders.Count;
        var tally = new AmbiguousTally();
        var outer = _tally.Value;
        var relinked = 0;
        _tally.Value = tally;
        try
        {
            // 1. Removed: the ratings on a removed item, or on an item of a removed series, season or album (one event for
            // the folder), unless the item's library folder is unavailable.
            var removed = new Dictionary<Guid, ItemChange>();
            foreach (var change in batch.Removed.Concat(batch.RemovedFolders))
            {
                if (change.ItemId != Guid.Empty)
                {
                    removed.TryAdd(change.ItemId, change);
                }
            }

            if (removed.Count > 0)
            {
                var (detached, held) = await DetachRemovedAsync(removed, cancellationToken).ConfigureAwait(false);
                summary["Detached"] = detached;
                summary["Held"] = held;
            }

            // 2. The verify sweep, for what a removed folder took with it silently (a music artist's albums).
            if (batch.RemovedFolders.Count > 0)
            {
                var sweep = await _verifier().SweepAsync(VerifySweepReason.RemovedFolders, cancellationToken).ConfigureAwait(false);
                var ours = sweep.Owners.FirstOrDefault(o => string.Equals(o.Owner, StoreName, StringComparison.Ordinal));
                summary["Swept"] = ours?.Detached ?? 0;

                // The ratings the sweep kept attached count in Held with step 1's; the sweep calls
                // DetachAsync only when it found items missing.
                var sweptHeld = ours is { Missing: > 0 } ? Volatile.Read(ref _lastSweepHeld) : 0;
                summary["SweptHeld"] = sweptHeld;
                summary["Held"] = (summary.TryGetValue("Held", out var stepOne) && stepOne is int held ? held : 0) + sweptHeld;
            }

            // 3. Updated items: fresh snapshots for the ratings on them (or on the episodes of an updated series or season,
            // the tracks of an updated album), and merged versions moved to their primary.
            if (batch.Updated.Count > 0)
            {
                var (refreshed, merged) = await RefreshAsync(batch.Updated.Select(c => c.ItemId).Where(id => id != Guid.Empty).ToHashSet(), cancellationToken).ConfigureAwait(false);
                summary["Refreshed"] = refreshed;
                summary["Merged"] = merged;
            }

            // 4. Added and updated items: held ratings back at their path, then the detached ratings these items could match.
            if (batch.Added.Count > 0 || batch.Updated.Count > 0)
            {
                var ids = batch.Added.Concat(batch.Updated).Select(c => c.ItemId).Where(id => id != Guid.Empty).ToHashSet();
                var (relocated, resolve) = await ReattachAsync(ids, cancellationToken).ConfigureAwait(false);
                summary["Relocated"] = relocated;
                summary["Resolve"] = resolve?.ToDictionary();
                relinked = resolve?.Relinked ?? 0;
            }
        }
        finally
        {
            _tally.Value = outer;
        }

        // One Activity Log entry for the whole batch, whichever step created the Ambiguous rows.
        summary["Ambiguous"] = tally.New;
        await ReportAmbiguousAsync(tally.New, cancellationToken).ConfigureAwait(false);
        summary["Milliseconds"] = (long)(Now() - started).TotalMilliseconds;
        lock (_statusLock)
        {
            _lastBatch = summary;
        }

        LogBatch(summary, relinked);
        ReportLookupFailures("a library change batch");
    }

    private async Task<(int Detached, int Held)> DetachRemovedAsync(Dictionary<Guid, ItemChange> removed, CancellationToken cancellationToken)
    {
        var rows = _store.GetOn(removed.Keys, includeDetached: false);
        if (rows.Count == 0)
        {
            return (0, 0);
        }

        var now = Now();
        var availability = LibraryAvailability.Read(_library, Logger);
        var detach = new Dictionary<Guid, IdentitySnapshot>();
        var paths = new Dictionary<Guid, string?>();
        var heldCount = 0;
        foreach (var item in rows.GroupBy(r => r.ItemId))
        {
            // An item that is there (re-added in the same scan, or an episode whose old season was replaced) keeps its
            // ratings: only an item the library no longer has detaches them.
            if (Lookup(item.Key) is not null)
            {
                continue;
            }

            var identities = item.ToDictionary(r => r.Id, r => removed.TryGetValue(r.ItemId, out var change) ? Complete(r.Identity, change.Identity) : r.Identity);
            var path = identities.Values.Select(i => i.Path).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
            if (availability.HoldReason(path) is { } reason)
            {
                Hold(item.Key, reason, path, item.First().Identity.Kind, item.Select(r => r.Id).ToList(), now);
                heldCount += item.Count();
                continue;
            }

            foreach (var (id, identity) in identities)
            {
                detach[id] = identity;
            }

            paths[item.Key] = path;
        }

        foreach (var guarded in GuardMassDetach(availability, paths, "a library change"))
        {
            var on = rows.Where(r => r.ItemId == guarded).ToList();
            Hold(guarded, LibraryAvailability.FolderUnavailable, paths[guarded], on[0].Identity.Kind, on.Select(r => r.Id).ToList(), now, massDetach: true);
            heldCount += on.Count;
            foreach (var row in on)
            {
                detach.Remove(row.Id);
            }
        }

        if (detach.Count == 0)
        {
            return (0, heldCount);
        }

        var outcome = await _store.WriteAsync(
            w =>
            {
                var result = new WriteOutcome();
                foreach (var row in w.GetOn(removed.Keys, includeDetached: false))
                {
                    // Only a rating still on the item the decision was made on (a catch-up may have moved it since).
                    if (detach.TryGetValue(row.Id, out var identity) && identity.ItemId == row.ItemId)
                    {
                        var completed = Complete(row.Identity, removed.TryGetValue(row.ItemId, out var change) ? change.Identity : null);
                        w.Upsert(row with { Identity = completed, DetachedUtc = now, DetachReason = RatingValues.DetachReason.Removed });
                        result.Detached.Add((row.Id, row.ItemId, RatingValues.DetachReason.Removed));
                    }
                }

                return result;
            },
            cancellationToken).ConfigureAwait(false);
        Unhold(outcome.Detached.Select(d => d.ItemId));
        LogDetached(outcome, "their item, or its series, season or album, was removed from the library");
        return (outcome.Detached.Count, heldCount);
    }

    // Fresh snapshots for the attached ratings on updated items, written only where the stored one differs (after normalising
    // the runtime), one write per BatchSize items; an item merged into another version takes its ratings to the primary.
    private async Task<(int Refreshed, int Merged)> RefreshAsync(HashSet<Guid> updated, CancellationToken cancellationToken)
    {
        var rows = _store.GetOn(updated, includeDetached: false);
        var itemIds = rows.Select(r => r.ItemId).Distinct().ToList();
        var refreshed = 0;
        var merged = 0;

        // The merged versions' moves of every chunk, summarised once at the end of the pass.
        var mergedMoves = new WriteOutcome();
        for (var start = 0; start < itemIds.Count; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var captured = new Dictionary<Guid, IdentitySnapshot>();
            var merges = new Dictionary<Guid, (Guid Id, IdentitySnapshot? Identity)>();
            var views = new Dictionary<Guid, Func<BaseItem, bool>?>();
            var moving = new HashSet<(Guid ItemId, Guid UserId)>();
            foreach (var id in itemIds.Skip(start).Take(BatchSize))
            {
                if (Lookup(id) is not { } item)
                {
                    // Gone: the verify sweep's (and LibraryAvailability's) to decide.
                    continue;
                }

                // A merged version's ratings go to the primary, each only when its member can open it;
                // the others stay on the version and take its snapshot.
                if (PrimaryOf(item, null, views) is { } primary)
                {
                    merges[id] = (primary.Id, CaptureOrNull(primary));
                    foreach (var row in rows.Where(r => r.ItemId == id))
                    {
                        if (CanOpen(row.UserId, primary, views))
                        {
                            moving.Add((id, row.UserId));
                        }
                    }
                }

                if (CaptureOrNull(item) is { } fresh)
                {
                    captured[id] = fresh;
                }
            }

            bool Moves(RatingRecord r) => merges.ContainsKey(r.ItemId) && moving.Contains((r.ItemId, r.UserId));
            var changed = rows.Any(r => Moves(r) || (captured.TryGetValue(r.ItemId, out var fresh) && !fresh.Equals(r.Identity)));
            if (changed && !_store.IsReadOnly)
            {
                var now = Now();
                var outcome = await _store.WriteAsync(
                    w =>
                    {
                        var result = new WriteOutcome();
                        foreach (var row in w.GetOn(captured.Keys.Concat(merges.Keys).Distinct().ToList(), includeDetached: false))
                        {
                            if (!Moves(row))
                            {
                                if (captured.TryGetValue(row.ItemId, out var fresh) && !fresh.Equals(row.Identity))
                                {
                                    w.Upsert(row with { Identity = fresh });
                                    result.Refreshed++;
                                }
                            }
                            else if (merges.TryGetValue(row.ItemId, out var target))
                            {
                                var from = row.ItemId;
                                if (Attach(w, row, target.Id, target.Identity ?? row.Identity with { ItemId = target.Id }, now, now, result))
                                {
                                    result.Moved.Add((row.Id, from, target.Id, nameof(MatchStrength.Exact), MergedVersionReason));
                                    w.AppendModerationLog(new ModerationLogRecord
                                    {
                                        AtUtc = now,
                                        Action = RatingValues.ModerationAction.Relink,
                                        RatingId = row.Id,
                                        TargetUserId = row.UserId,
                                        ItemId = target.Id,
                                        Reason = MergedVersionReason,
                                        Details = string.Create(CultureInfo.InvariantCulture, $"{{\"FromItemId\":\"{from:N}\"}}")
                                    });
                                }
                            }
                        }

                        return Ambiguous(w, result, now);
                    },
                    cancellationToken).ConfigureAwait(false);
                refreshed += outcome.Refreshed;
                merged += outcome.Moved.Count;
                LogMoves(outcome, "Merged version", summarize: false);
                mergedMoves.Moved.AddRange(outcome.Moved);
                mergedMoves.Conflicts.AddRange(outcome.Conflicts);
                await NoteAmbiguousAsync(outcome.NewAmbiguous, cancellationToken).ConfigureAwait(false);
            }

            await Task.Yield();
        }

        LogMovesSummary(mergedMoves, "Merged version");
        if (refreshed > 0)
        {
            Logger.LogDebug("{Refreshed} ratings took their updated items' snapshots", refreshed);
        }

        return (refreshed, merged);
    }

    // Step 4: held ratings whose item came back with its id are no longer held; those whose path an added or updated item has
    // under another id move there; then the detached ratings these items could match go to the kit's resolver: the same id
    // back, the same path, a strong key in common, or a move-journal line from their id.
    private async Task<(int Relocated, DetachedRunResult? Resolve)> ReattachAsync(HashSet<Guid> ids, CancellationToken cancellationToken)
    {
        Unhold(ids);
        var items = new List<(BaseItem Item, IdentitySnapshot Identity)>();
        foreach (var id in ids)
        {
            if (Lookup(id) is { } item && CaptureOrNull(item) is { } identity)
            {
                items.Add((item, identity));
            }
        }

        var paths = new Dictionary<string, BaseItem>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (item, identity) in items)
        {
            if (LibraryAvailability.TryNormalize(identity.Path, out var full))
            {
                paths.TryAdd(full, item);
            }
        }

        var relocated = await RelocateHeldAsync(paths, cancellationToken).ConfigureAwait(false);

        var detached = _store.IsReadOnly ? [] : _store.GetDetached();
        var guarded = GuardHeldRows();
        if (detached.Count == 0 && guarded.Count == 0)
        {
            return (relocated, null);
        }

        var keys = items.SelectMany(i => ItemIdentity.StrongKeys(i.Identity)).ToHashSet(StringComparer.Ordinal);
        var journal = _moves.Read();
        var moved = journal.Lines.Select(l => l.OldId).ToHashSet();
        bool CouldMatch(RatingRecord r) =>
            ids.Contains(r.ItemId)
            || moved.Contains(r.ItemId)
            || (LibraryAvailability.TryNormalize(r.Identity.Path, out var full) && paths.ContainsKey(full))
            || (keys.Count > 0 && ItemIdentity.StrongKeys(r.Identity).Any(keys.Contains));
        var candidates = detached.Where(CouldMatch).ToList();

        // The mass-detach guard's ratings too (a renamed folder that held every rated item), as detached since they were held.
        var heldCandidates = guarded.Where(g => CouldMatch(g.Row)).Select(g => g.Row with { DetachedUtc = g.SinceUtc }).ToList();
        if (candidates.Count == 0 && heldCandidates.Count == 0)
        {
            return (relocated, null);
        }

        var result = await _detached().ResolveDetachedAsync(this, [.. ToDetached(candidates), .. ToDetached(heldCandidates)], cancellationToken).ConfigureAwait(false);
        return (relocated, result);
    }
}
