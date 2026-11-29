using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Services;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Lifecycle;

/// <summary>
/// The ratings kept attached on items that are gone: holds, the mass-detach guard, Detach now and the relocation at a path.
/// </summary>
internal sealed partial class RatingsLibraryConsumer
{
    // What an item at a held rating's path does with it (Judge).
    private enum AtPath
    {
        // It takes the rating (an Exact match by path).
        Takes,

        // Another title (strong ids that contradict): left Ambiguous.
        ConflictingProviderIds,

        // A file of another kind without a strong id in common: left Ambiguous.
        KindChanged,

        // A folder of another kind: no replacement, the hold stays.
        Ignored
    }

    /// <summary>
    /// Detaches held ratings now (Data → Detached &amp; ambiguous: Detach now): a hold never expires, so an
    /// admin who knows the items are gone for good detaches the ratings kept on them, as <c>Missing</c>, each one logged in the
    /// moderation log (<c>Detach</c>, the admin, the reason it was held for and since when), the whole call in one Activity
    /// Log entry by id. An item that isn't held now is left alone: back in the library (it is no longer held), or not checked
    /// since the server started (Diagnostics' <c>HeldCheckedUtc</c> is null until the startup sweep). Whether an item is back
    /// is asked again under the write, so one back between the first look and the write keeps its
    /// ratings and counts as no longer held.
    /// </summary>
    /// <param name="itemIds">The held items whose ratings to detach.</param>
    /// <param name="adminId">The admin who asked; null for an API key.</param>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>How many items and ratings were detached, and how many of the items asked for weren't held.</returns>
    /// <exception cref="Kit.Api.PluginException">503 while the ratings database is read-only.</exception>
    public async Task<(int Items, int Ratings, int NotHeld)> DetachHeldAsync(IReadOnlyCollection<Guid> itemIds, Guid? adminId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        _store.ThrowIfReadOnly();
        var requested = itemIds.Where(id => id != Guid.Empty).ToHashSet();
        var held = new Dictionary<Guid, HeldItem>();
        lock (_statusLock)
        {
            foreach (var id in requested)
            {
                if (_held.TryGetValue(id, out var item))
                {
                    held[id] = item;
                }
            }
        }

        // One that came back since is no longer held: never detached from an item that is there.
        var back = held.Keys.Where(id => Lookup(id) is not null).ToList();
        Unhold(back);
        foreach (var id in back)
        {
            held.Remove(id);
        }

        var notHeld = requested.Count - held.Count;
        if (held.Count == 0)
        {
            return (0, 0, notHeld);
        }

        var now = Now();
        var backNow = new HashSet<Guid>();
        var outcome = await _store.WriteAsync(
            w =>
            {
                var result = new WriteOutcome();
                var looked = new Dictionary<Guid, bool>();
                backNow.Clear();
                foreach (var row in w.GetOn(held.Keys.ToList(), includeDetached: false))
                {
                    if (!held.TryGetValue(row.ItemId, out var item))
                    {
                        continue;
                    }

                    // Asked again under the write: an item back since the look above keeps its ratings.
                    if (!looked.TryGetValue(row.ItemId, out var isBack))
                    {
                        isBack = Lookup(row.ItemId) is not null;
                        looked[row.ItemId] = isBack;
                    }

                    if (isBack)
                    {
                        backNow.Add(row.ItemId);
                        continue;
                    }

                    w.Upsert(row with { DetachedUtc = now, DetachReason = RatingValues.DetachReason.Missing });
                    result.Detached.Add((row.Id, row.ItemId, RatingValues.DetachReason.Missing));
                    w.AppendModerationLog(new ModerationLogRecord
                    {
                        AtUtc = now,
                        ActorUserId = adminId,
                        Action = RatingValues.ModerationAction.Detach,
                        RatingId = row.Id,
                        TargetUserId = row.UserId,
                        ItemId = row.ItemId,
                        Reason = item.Reason,
                        Details = string.Create(CultureInfo.InvariantCulture, $"{{\"HeldSinceUtc\":\"{FormatTime(item.SinceUtc)}\",\"MassDetach\":{(item.MassDetach ? "true" : "false")}}}")
                    });
                }

                return result;
            },
            cancellationToken).ConfigureAwait(false);
        Unhold(held.Keys);
        LogDetached(outcome, "detached from Data > Detached & ambiguous by " + AdminActor.Of(adminId));
        var items = outcome.Detached.Select(d => d.ItemId).Distinct().Count();
        await ReportHeldDetachedAsync(outcome.Detached, adminId, cancellationToken).ConfigureAwait(false);
        return (items, outcome.Detached.Count, notHeld + backNow.Count);
    }

    // A rating kept attached although its item is gone (the data-safety rule): logged once when it starts, with ids only.
    // It is held since the first time, whatever the reason later.
    private void Hold(Guid itemId, string reason, string? path, string kind, IReadOnlyList<Guid> ratingIds, DateTime now, bool massDetach = false)
    {
        bool known;
        lock (_statusLock)
        {
            var exists = _held.TryGetValue(itemId, out var before);
            known = exists && before!.Reason == reason && before.MassDetach == massDetach;
            _held[itemId] = new HeldItem(reason, exists ? before!.SinceUtc : now, path, kind, ratingIds, massDetach);
        }

        if (known)
        {
            Logger.LogDebug("{Count} ratings on item {ItemId} stay attached ({Reason})", ratingIds.Count, itemId, reason);
        }
        else
        {
            Logger.LogInformation(
                "{Count} ratings on item {ItemId} stay attached although the item is gone: {Reason} ({RatingIds})",
                ratingIds.Count,
                itemId,
                reason,
                string.Join(", ", ratingIds));
        }
    }

    // Held items the library has again (back with their own id) are no longer held.
    private void PruneHeld()
    {
        List<Guid> held;
        lock (_statusLock)
        {
            held = [.. _held.Keys];
        }

        Unhold(held.Where(id => Lookup(id) is not null).ToList());
    }

    private void Unhold(IEnumerable<Guid> itemIds)
    {
        lock (_statusLock)
        {
            foreach (var id in itemIds)
            {
                _held.Remove(id);
            }
        }
    }

    // Ratings that left their held items (moved, or detached as Ambiguous): each leaves its item's list (Diagnostics'
    // Held[].RatingIds, which the Data tab counts), and an item none of whose ratings is attached to it any more is no
    // longer held. A rating that stayed is never released.
    private void Release(IReadOnlyCollection<(Guid ItemId, Guid RatingId)> left)
    {
        if (left.Count == 0)
        {
            return;
        }

        lock (_statusLock)
        {
            foreach (var item in left.GroupBy(l => l.ItemId))
            {
                if (_held.TryGetValue(item.Key, out var held))
                {
                    var gone = item.Select(l => l.RatingId).ToHashSet();
                    _held[item.Key] = held with { RatingIds = held.RatingIds.Where(id => !gone.Contains(id)).ToList() };
                }
            }
        }

        UnholdEmptied(left.Select(l => l.ItemId));
    }

    // Held items whose ratings all moved elsewhere (the kit's resolver took the mass-detach guard's) are no longer held.
    private void UnholdEmptied(IEnumerable<Guid> itemIds)
    {
        var ids = itemIds.Distinct().ToList();
        if (ids.Count == 0 || _store.IsReadOnly)
        {
            return;
        }

        var still = _store.GetOn(ids, includeDetached: false).Select(r => r.ItemId).ToHashSet();
        Unhold(ids.Where(id => !still.Contains(id)));
    }

    // When a verify sweep last looked at the held ratings: the last sweep's start, provided it got as far as this owner; null
    // while none has since the server started (the list is built by the sweeps and kept in memory only).
    private DateTime? HeldCheckedUtc()
    {
        try
        {
            return _verifier().LastSweep is { } sweep
                && sweep.Owners.Any(o => string.Equals(o.Owner, StoreName, StringComparison.Ordinal) && o.Skipped is null && o.Error is null)
                ? sweep.StartedUtc
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogDebug(ex, "Could not read the verify sweep's last run");
            return null;
        }
    }

    // The ratings the mass-detach guard holds (on the given items, or all of them), as detached since each item was first
    // held: the kit's resolver takes them as it takes a detached rating, and ApplyResolutionsAsync knows them by that time.
    private List<DetachedRecord> GuardHeldAsDetached(IReadOnlySet<Guid>? itemIds)
    {
        var rows = GuardHeldRows()
            .Where(g => itemIds is null || itemIds.Contains(g.Row.ItemId))
            .Select(g => g.Row with { DetachedUtc = g.SinceUtc })
            .ToList();
        return rows.Count == 0 ? [] : ToDetached(rows);
    }

    // The ratings a verify sweep's mass-detach guard holds for the first time since the server started, resolved at once:
    // after a restart the startup sweep holds a renamed folder's ratings again, and they follow the
    // rename now rather than at the next daily run. A failure is logged; the daily resolve tries again.
    private async Task ResolveNewlyGuardedAsync(IReadOnlySet<Guid> itemIds, CancellationToken cancellationToken)
    {
        if (itemIds.Count == 0)
        {
            return;
        }

        var held = GuardHeldAsDetached(itemIds);
        if (held.Count == 0)
        {
            return;
        }

        try
        {
            var result = await _detached().ResolveDetachedAsync(this, held, cancellationToken).ConfigureAwait(false);
            if (result.Relinked > 0)
            {
                Logger.LogInformation("{Relinked} of {Checked} ratings the mass-detach guard holds followed their items", result.Relinked, result.Checked);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "The ratings the mass-detach guard holds couldn't be resolved now; the daily maintenance tries again");
        }
    }

    // The ratings the mass-detach guard holds, with the time each item was first held, for the kit's resolver.
    private List<(RatingRecord Row, DateTime SinceUtc)> GuardHeldRows()
    {
        Dictionary<Guid, DateTime> guarded;
        lock (_statusLock)
        {
            guarded = _held.Where(h => h.Value.MassDetach).ToDictionary(h => h.Key, h => h.Value.SinceUtc);
        }

        if (guarded.Count == 0 || _store.IsReadOnly)
        {
            return [];
        }

        return _store.GetOn(guarded.Keys.ToList(), includeDetached: false)
            .Where(r => guarded.ContainsKey(r.ItemId))
            .Select(r => (r, guarded[r.ItemId]))
            .ToList();
    }

    // The mass-detach guard: of the items one pass would detach, those that are every rated item of their
    // library folder at once, at least MassDetachMinItems of them, with none of the folder's other rated items there (held
    // for a reason of its own, a file still on disk, proves the folder). Items the guard already holds count as gone. A
    // path in no library folder is not guarded.
    private HashSet<Guid> GuardMassDetach(LibraryAvailability availability, IReadOnlyDictionary<Guid, string?> wouldDetach, string pass)
    {
        var guardedFolders = wouldDetach
            .Select(d => (Item: d.Key, Folder: availability.FolderOf(d.Value)))
            .Where(d => d.Folder is not null)
            .GroupBy(d => d.Folder!, LibraryAvailability.PathComparer)
            .ToList();
        if (guardedFolders.Count == 0)
        {
            return [];
        }

        HashSet<Guid> alreadyGuarded;
        lock (_statusLock)
        {
            alreadyGuarded = _held.Where(h => h.Value.MassDetach).Select(h => h.Key).ToHashSet();
        }

        // Every attached rated item, by library folder.
        var attached = _store.GetOn(_store.GetAttachedItemIds(), includeDetached: false)
            .GroupBy(r => r.ItemId)
            .Select(g => (Item: g.Key, Folder: availability.FolderOf(g.Select(r => r.Identity.Path).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)))))
            .Where(a => a.Folder is not null)
            .ToLookup(a => a.Folder!, a => a.Item, LibraryAvailability.PathComparer);
        var held = new HashSet<Guid>();
        foreach (var folder in guardedFolders)
        {
            var gone = folder.Select(d => d.Item).ToHashSet();
            var others = attached[folder.Key].Where(id => !gone.Contains(id)).ToList();
            var there = others.Count(id => !alreadyGuarded.Contains(id));
            var total = gone.Count + (others.Count - there);
            if (there > 0 || total < MassDetachMinItems)
            {
                continue;
            }

            held.UnionWith(gone);
            Logger.LogWarning(
                "{Items} rated items of one library folder would detach at once in {Pass} ({Total} rated items there in all, none left), so their ratings stay attached as {Reason}: the folder may hold another drive's contents. Data > Detached & ambiguous lists them and can detach them",
                gone.Count,
                pass,
                total,
                LibraryAvailability.FolderUnavailable);
        }

        return held;
    }

    // Any item at a path, its kind judged by the caller (Judge), alternate versions and owned items included (Jellyfin 12
    // hides them from FindByPath); a blank path is never looked up (10.11's FindByPath then answers with the newest item
    // of the whole library).
    private BaseItem? FindAnyAtPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return KitItemQueries.FindAnyByPath(_library, path, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NoteLookupFailure(ex);
            Logger.LogDebug(ex, "Could not look up the item at a rated item's path");
            return null;
        }
    }

    // What an item at a held rating's path under another id does with it: one of the rating's kind takes it
    // unless their strong ids contradict (another film); a file of another kind (a Movie back as a Video) takes it only when a
    // strong id agrees, and otherwise leaves it Ambiguous. An item of another kind where the rating's is a folder (a series and
    // its season, an album) is no replacement and leaves the hold as it is.
    private static AtPath Judge(IdentitySnapshot identity, BaseItem atPath)
    {
        if (string.Equals(ItemIdentity.KindOf(atPath), identity.Kind, StringComparison.Ordinal))
        {
            return IdentityResolver.ConflictsWith(identity, atPath) ? AtPath.ConflictingProviderIds : AtPath.Takes;
        }

        if (atPath.IsFolder || !FileKinds.Contains(identity.Kind))
        {
            return AtPath.Ignored;
        }

#if JELLYFIN_12
        // Jellyfin 12 re-creates a local alternate version stored as a Video under a Movie as a Movie, under a new id
        // (its id hashes the type): the same file, still a version, so it takes the rating unless strong ids contradict.
        if (identity.Kind == nameof(BaseItemKind.Video) && atPath is Video version && KitItemQueries.PrimaryVersionGuid(version) is not null)
        {
            return IdentityResolver.ConflictsWith(identity, atPath) ? AtPath.ConflictingProviderIds : AtPath.Takes;
        }
#endif

        return IdentityResolver.CompareIds(identity, atPath) == MatchStrength.Strong ? AtPath.Takes : AtPath.KindChanged;
    }

    // A held rating that the item at its path can't take: it stops being held and is left Ambiguous, with that item as its
    // candidate, for the admin. What the member wrote never changes.
    private static void LeaveAmbiguous(IRatingsWriter writer, RatingRecord row, BaseItem candidate, AtPath why, DateTime now, WriteOutcome outcome)
    {
        writer.Upsert(row with { DetachedUtc = now, DetachReason = RatingValues.DetachReason.Ambiguous });
        outcome.NewAmbiguous++;
        outcome.Ambiguous.Add((row.Id, row.ItemId, why.ToString(), [candidate.Id]));
    }

    // An item back at a held rating's path under another id takes it: an Exact match by path (the same file, so the same
    // library folder), under the conflict rule; a merged item's primary only when the member can open it (Land).
    private void Relocate(IRatingsWriter writer, RatingRecord row, BaseItem target, DateTime now, WriteOutcome outcome, IDictionary<Guid, Func<BaseItem, bool>?> views)
    {
        var landing = Land(target, row.UserId, views);
        var from = row.ItemId;
        if (Attach(writer, row, landing.Id, landing.Identity ?? row.Identity with { ItemId = landing.Id, Path = target.Path }, now, now, outcome))
        {
            outcome.Moved.Add((row.Id, from, landing.Id, nameof(MatchStrength.Exact), nameof(MatchSource.Path)));
        }
    }

    // Held ratings whose path an added or updated item has under another id: judged (Judge) on each rating, so one of the
    // rating's kind takes it, another title or another kind without an id in common leaves it Ambiguous, and a folder of
    // another kind leaves the hold as it is.
    private async Task<int> RelocateHeldAsync(Dictionary<string, BaseItem> paths, CancellationToken cancellationToken)
    {
        var atPaths = new Dictionary<Guid, BaseItem>();
        lock (_statusLock)
        {
            foreach (var (itemId, held) in _held)
            {
                if (LibraryAvailability.TryNormalize(held.Path, out var full) && paths.TryGetValue(full, out var item) && item.Id != itemId)
                {
                    atPaths[itemId] = item;
                }
            }
        }

        if (atPaths.Count == 0 || _store.IsReadOnly)
        {
            return 0;
        }

        var now = Now();
        var views = new Dictionary<Guid, Func<BaseItem, bool>?>();
        var outcome = await _store.WriteAsync(
            w =>
            {
                var result = new WriteOutcome();
                foreach (var row in w.GetOn(atPaths.Keys.ToList(), includeDetached: false))
                {
                    if (!atPaths.TryGetValue(row.ItemId, out var target))
                    {
                        continue;
                    }

                    // Either way the rating leaves the held item: moved there, or (the member's newer rating there, or
                    // another title or kind) detached as Ambiguous.
                    switch (Judge(row.Identity, target))
                    {
                        case AtPath.Takes:
                            Relocate(w, row, target, now, result, views);
                            result.Unheld.Add((row.ItemId, row.Id));
                            break;
                        case AtPath.Ignored:
                            break;
                        case var why:
                            LeaveAmbiguous(w, row, target, why, now, result);
                            result.Unheld.Add((row.ItemId, row.Id));
                            break;
                    }
                }

                return Ambiguous(w, result, now);
            },
            cancellationToken).ConfigureAwait(false);
        Release(outcome.Unheld);
        LogMoves(outcome, "Path");
        LogAmbiguous(outcome);
        await NoteAmbiguousAsync(outcome.NewAmbiguous, cancellationToken).ConfigureAwait(false);
        return outcome.Moved.Count;
    }

    // A rated item kept attached although it is gone: why, since when, its stored path and kind (for the relocation and the
    // guard's library folder; the path is never logged), the ratings on it, and whether the mass-detach guard holds it.
    private sealed record HeldItem(string Reason, DateTime SinceUtc, string? Path, string Kind, IReadOnlyList<Guid> RatingIds, bool MassDetach);
}
