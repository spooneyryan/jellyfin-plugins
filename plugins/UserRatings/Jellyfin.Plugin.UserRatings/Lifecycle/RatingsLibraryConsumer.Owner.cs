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
/// The kit's detached-record owner: the verify sweep's detach, the resolver's relinks, the archive and its reattach, purges.
/// </summary>
internal sealed partial class RatingsLibraryConsumer
{
    /// <inheritdoc />
    public IReadOnlyCollection<Guid> GetAttachedItemIds() => _store.IsReadOnly ? [] : _store.GetAttachedItemIds();

    /// <summary>
    /// The verify sweep's detach: the ratings on items the library no longer has detach as <c>Missing</c>,
    /// except where <see cref="LibraryAvailability"/> says to keep them (their library folder unavailable, their file still on
    /// disk: then an item at the same path under another id takes them, an Exact match, unless it is another title or another
    /// kind, which leaves them Ambiguous) or where they would be every rated item of their library folder at once (the
    /// mass-detach guard). Held ratings that the sweep no longer lists are no longer held.
    /// </summary>
    /// <param name="itemIds">The items the sweep didn't find.</param>
    /// <param name="detachedUtc">The sweep's time.</param>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>How many ratings were detached.</returns>
    public async Task<int> DetachAsync(IReadOnlyCollection<Guid> itemIds, DateTime detachedUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var ids = itemIds.Where(id => id != Guid.Empty).ToHashSet();
        lock (_statusLock)
        {
            foreach (var gone in _held.Keys.Where(id => !ids.Contains(id)).ToList())
            {
                _held.Remove(gone);
            }
        }

        Volatile.Write(ref _lastSweepHeld, 0);
        if (ids.Count == 0 || _store.IsReadOnly)
        {
            return 0;
        }

        var availability = LibraryAvailability.Read(_library, Logger);
        var rows = _store.GetOn(ids, includeDetached: false).Where(r => ids.Contains(r.ItemId)).ToList();
        var detach = new Dictionary<Guid, string?>();
        var relocate = new Dictionary<Guid, BaseItem>();
        var ambiguous = new Dictionary<Guid, (BaseItem Item, AtPath Why)>();
        var heldCount = 0;
        foreach (var item in rows.GroupBy(r => r.ItemId))
        {
            var first = item.First();
            var path = item.Select(r => r.Identity.Path).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
            var reason = availability.HoldReason(path);
            if (reason is null)
            {
                detach[item.Key] = path;
                continue;
            }

            if (reason == LibraryAvailability.StillOnDisk && FindAnyAtPath(path) is { } atPath && atPath.Id != item.Key)
            {
                var judged = Judge(first.Identity, atPath);
                if (judged == AtPath.Takes)
                {
                    relocate[item.Key] = atPath;
                    continue;
                }

                if (judged != AtPath.Ignored)
                {
                    ambiguous[item.Key] = (atPath, judged);
                    continue;
                }
            }

            Hold(item.Key, reason, path, first.Identity.Kind, item.Select(r => r.Id).ToList(), detachedUtc);
            heldCount += item.Count();
        }

        HashSet<Guid> wasGuarded;
        lock (_statusLock)
        {
            wasGuarded = _held.Where(h => h.Value.MassDetach).Select(h => h.Key).ToHashSet();
        }

        var newlyGuarded = new HashSet<Guid>();
        foreach (var guarded in GuardMassDetach(availability, detach, "the verify sweep"))
        {
            var on = rows.Where(r => r.ItemId == guarded).ToList();
            Hold(guarded, LibraryAvailability.FolderUnavailable, detach[guarded], on[0].Identity.Kind, on.Select(r => r.Id).ToList(), detachedUtc, massDetach: true);
            heldCount += on.Count;
            detach.Remove(guarded);
            if (!wasGuarded.Contains(guarded))
            {
                newlyGuarded.Add(guarded);
            }
        }

        Volatile.Write(ref _lastSweepHeld, heldCount);
        await ResolveNewlyGuardedAsync(newlyGuarded, cancellationToken).ConfigureAwait(false);
        if (detach.Count == 0 && relocate.Count == 0 && ambiguous.Count == 0)
        {
            return 0;
        }

        var views = new Dictionary<Guid, Func<BaseItem, bool>?>();
        var outcome = await _store.WriteAsync(
            w =>
            {
                var result = new WriteOutcome();
                foreach (var row in w.GetOn(detach.Keys.Concat(relocate.Keys).Concat(ambiguous.Keys).ToList(), includeDetached: false))
                {
                    if (detach.ContainsKey(row.ItemId))
                    {
                        w.Upsert(row with { DetachedUtc = detachedUtc, DetachReason = RatingValues.DetachReason.Missing });
                        result.Detached.Add((row.Id, row.ItemId, RatingValues.DetachReason.Missing));
                    }
                    else if (relocate.TryGetValue(row.ItemId, out var target))
                    {
                        Relocate(w, row, target, detachedUtc, result, views);
                    }
                    else if (ambiguous.TryGetValue(row.ItemId, out var candidate))
                    {
                        LeaveAmbiguous(w, row, candidate.Item, candidate.Why, detachedUtc, result);
                    }
                }

                return Ambiguous(w, result, detachedUtc);
            },
            cancellationToken).ConfigureAwait(false);
        Unhold(outcome.Detached.Select(d => d.ItemId).Concat(relocate.Keys).Concat(ambiguous.Keys));
        LogDetached(outcome, "the verify sweep didn't find their item");
        LogMoves(outcome, "Path");
        LogAmbiguous(outcome);
        ReportLookupFailures("the verify sweep");
        await NoteAmbiguousAsync(outcome.NewAmbiguous, cancellationToken).ConfigureAwait(false);
        return outcome.Detached.Count;
    }

    /// <summary>
    /// Gets the detached ratings as the kit resolves them: with the member's id when the server knows the member (resolved in
    /// their view), without one for a former or orphaned member's (whom the kit couldn't resolve in), attached
    /// since <see cref="RatingRecord.AttachedSinceUtc"/> (for the move journal's lines).
    /// </summary>
    /// <returns>The detached ratings, oldest detach first.</returns>
    public IReadOnlyList<DetachedRecord> GetDetached() => _store.IsReadOnly ? [] : ToDetached(_store.GetDetached());

    /// <summary>
    /// Gets the ratings a full re-resolution resolves (the daily step and the startup one): the
    /// detached ones, and those the mass-detach guard holds, as detached since they were first held (as a batch's step 4
    /// passes them), so a renamed folder's ratings follow the rename even when the batch that would have taken them never
    /// came (the server restarted between the scan and the batch). <see cref="ApplyResolutionsAsync"/> moves a held one inside
    /// its library folder, onto an item its member hasn't rated, or leaves it held; Diagnostics' detached count doesn't include
    /// them.
    /// </summary>
    /// <returns>The detached ratings, then the held ones.</returns>
    public IReadOnlyList<DetachedRecord> GetResolvable()
    {
        var held = GuardHeldAsDetached(null);
        return held.Count == 0 ? GetDetached() : [.. GetDetached(), .. held];
    }

    /// <inheritdoc />
    public bool ContainsRecord(string id) => Guid.TryParse(id, out var guid) && _store.Get(guid) is not null;

    /// <inheritdoc />
    /// <remarks>An archived rating of a deleted user whose policy's rewrite is pending
    /// (<see cref="RatingsUserDataOwner.ArchivePurgesKey"/>), or of a rating whose review was removed
    /// (<see cref="ArchivedLinePurges.Key"/>), is in no export and no count. The two Meta values are read once per store
    /// generation; a store that can't be read holds nothing back (the export then fails on its own).</remarks>
    public bool IsPurgePending(ArchivedRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var (users, ids) = PendingPurges();
        return ArchivedLinePurges.Matches(ids, record) || users.Any(p => p.Matches(record));
    }

    private (IReadOnlyList<RatingsUserDataOwner.PendingPurge> Users, IReadOnlySet<Guid> Ids) PendingPurges()
    {
        var generation = _store.Generation;
        lock (_statusLock)
        {
            if (_pendingPurges is { } cached && cached.Generation == generation)
            {
                return (cached.Users, cached.Ids);
            }
        }

        try
        {
            var users = RatingsUserDataOwner.PendingPurgesOf(_store.GetMeta(RatingsUserDataOwner.ArchivePurgesKey));
            var ids = ArchivedLinePurges.PendingOf(_store.GetMeta(ArchivedLinePurges.Key)).ToHashSet();
            lock (_statusLock)
            {
                _pendingPurges = (generation, users, ids);
            }

            return (users, ids);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogDebug(ex, "The pending archive purges couldn't be read");
            return ([], new HashSet<Guid>());
        }
    }

    /// <inheritdoc />
    /// <remarks>A detached rating relinks under the conflict rule, or is marked Ambiguous. A rating the mass-detach guard holds
    /// (<see cref="GetResolvable"/>) relinks only inside the library folder it was held in and only onto an item its member
    /// has no other rating on; otherwise it stays held, attached to its own item. A relink onto a
    /// merged version lands on its primary when the rating's member can open it, on the version itself otherwise.</remarks>
    public async Task<int> ApplyResolutionsAsync(IReadOnlyList<DetachedResolution> resolutions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resolutions);
        if (resolutions.Count == 0 || _store.IsReadOnly)
        {
            return 0;
        }

        // The ratings the mass-detach guard holds, which a full re-resolution and a batch's added and updated items may take
        // (GetResolvable and ReattachAsync pass them with the time they were held as their DetachedUtc), and their paths.
        Dictionary<Guid, (DateTime SinceUtc, string? Path)> guarded;
        lock (_statusLock)
        {
            guarded = _held.Where(h => h.Value.MassDetach).ToDictionary(h => h.Key, h => (h.Value.SinceUtc, h.Value.Path));
        }

        // Where each relink lands: the item, or the primary version it was merged into when the rating's member can open it
        // (so a rating never reattaches to a hidden copy, nor to one its member can't see).
        var views = new Dictionary<Guid, Func<BaseItem, bool>?>();
        var landings = new Dictionary<(Guid ItemId, Guid? UserId), Landing>();
        LibraryAvailability? availability = null;
        var elsewhere = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resolution in resolutions)
        {
            if (resolution.Result is not { ShouldRelink: true, ItemId: { } newId } result)
            {
                continue;
            }

            var record = resolution.Record;
            if (!landings.TryGetValue((newId, record.UserId), out var landing))
            {
                landing = result.Item is { } item ? Land(item, record.UserId, views) : new Landing(newId, null, null);
                landings[(newId, record.UserId)] = landing;
            }

            // (a) A held rating goes only to an item in the library folder the guard held it in (a renamed or moved folder
            // inside it, the guard's reason to resolve them): a copy in another library may be another drive's film, and the
            // held rating would never come back when its own item does. Every held rating, a former or
            // unknown member's too, which the kit resolves without a view.
            if (guarded.TryGetValue(record.Identity.ItemId, out var guard) && guard.SinceUtc == record.DetachedUtc)
            {
                availability ??= LibraryAvailability.Read(_library, Logger);
                if (!availability.InSameFolder(guard.Path ?? record.Identity.Path, landing.Path))
                {
                    elsewhere.Add(record.Id);
                }
            }
        }

        var now = Now();
        var outcome = await _store.WriteAsync(
            w =>
            {
                var written = new WriteOutcome();
                foreach (var resolution in resolutions)
                {
                    // Only a rating still detached as the resolver saw it: a member's edit, a relink or a new detach since wins.
                    // A rating the mass-detach guard holds (still attached to the item it was held on, held since the time it
                    // was passed with) moves only inside its library folder and only where its member has no other rating:
                    // otherwise it stays held where it is, and nothing else is touched. It is never detached, never marked
                    // Ambiguous, and never pushes out another rating through the conflict rule; it stops being held only once
                    // it has moved.
                    if (!Guid.TryParse(resolution.Record.Id, out var id) || w.Get(id) is not { } row)
                    {
                        continue;
                    }

                    var stillDetached = row.DetachedUtc is { } detachedUtc && detachedUtc == resolution.Record.DetachedUtc;
                    var held = row.DetachedUtc is null && resolution.Record.Identity.ItemId == row.ItemId
                        && guarded.TryGetValue(row.ItemId, out var guard) && guard.SinceUtc == resolution.Record.DetachedUtc;
                    if (!stillDetached && !held)
                    {
                        continue;
                    }

                    var result = resolution.Result;
                    if (result is { ShouldRelink: true, ItemId: { } newId })
                    {
                        if (held && elsewhere.Contains(resolution.Record.Id))
                        {
                            continue;
                        }

                        var target = landings[(newId, resolution.Record.UserId)];
                        var attached = result.Source == MatchSource.Journal && result.Chain?.Last is { } last ? last.Utc : now;
                        var from = row.ItemId;

                        // (b) A held rating never goes through the conflict rule: the member's own rating there stays as it is.
                        var moved = !(held && MemberRatedOther(w, row, target.Id))
                            && Attach(w, row, target.Id, target.Identity ?? row.Identity with { ItemId = target.Id }, attached, now, written);
                        if (moved)
                        {
                            written.Moved.Add((row.Id, from, target.Id, result.Strength.ToString(), result.Source.ToString()));
                        }

                        // (c) Released from its hold only when it moved.
                        if (held && moved)
                        {
                            written.Unheld.Add((from, row.Id));
                        }
                    }
                    else if (stillDetached && result.Outcome == ResolveOutcome.Ambiguous && row.DetachReason != RatingValues.DetachReason.Ambiguous)
                    {
                        w.Upsert(row with { DetachReason = RatingValues.DetachReason.Ambiguous });
                        written.NewAmbiguous++;
                        written.Ambiguous.Add((row.Id, row.ItemId, result.Reason.ToString(), result.Candidates.Select(c => c.ItemId).ToList()));
                    }
                }

                return Ambiguous(w, written, now);
            },
            cancellationToken).ConfigureAwait(false);
        LogMoves(outcome, "Resolve");
        LogAmbiguous(outcome);
        ReportLookupFailures("the detached ratings' resolve");
        Release(outcome.Unheld);
        if (elsewhere.Count > 0)
        {
            Logger.LogDebug("{Count} ratings the mass-detach guard holds stay held: their match is in another library folder", elsewhere.Count);
        }

        await NoteAmbiguousAsync(outcome.NewAmbiguous, cancellationToken).ConfigureAwait(false);
        return outcome.Moved.Count;
    }

    /// <inheritdoc />
    /// <remarks>The kit's archive step (the detached ratings' retention): the ratings detached at or before the cutoff, of every
    /// reason (Missing, Ambiguous, a JE import that never matched), each still detached as it was listed, go to
    /// <c>archive/userratings-archived.jsonl</c> whole (the row in the line's <c>Record</c>, <see cref="ArchivedRating"/>) and
    /// leave the live table without a tombstone. A rating the mass-detach guard holds, or one held while its library folder
    /// is unavailable, is attached, so it is never archived.</remarks>
    public async Task<IReadOnlyList<ArchivedRecord>> ArchiveAsync(DateTime detachedBefore, Action<IReadOnlyList<ArchivedRecord>> append, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(append);
        if (_store.IsReadOnly)
        {
            return [];
        }

        var due = _store.GetDetached().Where(r => r.DetachedUtc <= detachedBefore).ToList();
        if (due.Count == 0)
        {
            return [];
        }

        var known = due.Select(r => r.UserId).Distinct().ToDictionary(u => u, KnowsUser);
        var archived = await _store.WriteAsync(
            w =>
            {
                // Only a rating still detached as it was listed: a relink or a member's write since keeps it live.
                var rows = due.Select(r => (Listed: r, Row: w.Get(r.Id)))
                    .Where(p => p.Row is { DetachedUtc: { } d } && d == p.Listed.DetachedUtc)
                    .Select(p => p.Row!)
                    .ToList();
                if (rows.Count == 0)
                {
                    return (IReadOnlyList<ArchivedRecord>)[];
                }

                var records = rows.Select(r => ArchivedRating.ToArchive(r, known[r.UserId])).ToList();

                // The archive's write and flush, inside the transaction: if it throws, nothing leaves the table.
                append(records);
                foreach (var row in rows)
                {
                    w.RemoveArchived(row.Id);
                }

                return (IReadOnlyList<ArchivedRecord>)records;
            },
            cancellationToken).ConfigureAwait(false);
        foreach (var record in archived)
        {
            Logger.LogDebug("Rating {RatingId} archived: detached since {DetachedUtc:O}, longer than {Days} days", Guid.Parse(record.Id), record.DetachedUtc, DetachedRetentionDays);
        }

        if (archived.Count > 0)
        {
            Logger.LogInformation("{Count} ratings archived, detached longer than {Days} days: {RatingIds}", archived.Count, DetachedRetentionDays, FirstIds(archived.Select(r => Guid.Parse(r.Id))));
        }

        return archived;
    }

    /// <inheritdoc />
    /// <remarks>The kit's reattach from the archive: an archived rating whose item was found goes back into the live
    /// table, attached to it, on a merged version's primary when its member can open it. One that would only lose the
    /// conflict rule there (its member's rating of the item is as new or newer) stays in the archive and is counted in
    /// Diagnostics (<c>ArchiveSuperseded</c>; back as Ambiguous with its old detach time, it was
    /// archived again the next day, and came back again). One whose id is live again, whose record this version can't read,
    /// whose line the archive no longer holds as the resolver read it (purged or re-keyed for a deleted or remapped member
    /// since), or whose id has a tombstone (a deleted member's rating whose line a
    /// pending rewrite hasn't taken out yet), stays where it is.</remarks>
    public async Task<IReadOnlyList<string>> RestoreFromArchiveAsync(IReadOnlyList<DetachedResolution> matches, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(matches);
        if (matches.Count == 0 || _store.IsReadOnly)
        {
            return [];
        }

        var views = new Dictionary<Guid, Func<BaseItem, bool>?>();
        var landings = new Dictionary<(Guid ItemId, Guid? UserId), Landing>();
        var rows = new List<(string Id, long Seq, RatingRecord Row, Landing Target, ResolveResult Result)>();
        foreach (var match in matches)
        {
            if (match.Record is not ArchivedRecord archived || match.Result is not { ShouldRelink: true, ItemId: { } newId } result)
            {
                continue;
            }

            if (ArchivedRating.FromArchive(archived) is not { } row)
            {
                Logger.LogWarning("Archived rating {RatingId} is not a rating this version reads; it stays in the archive", archived.Id);
                continue;
            }

            if (!landings.TryGetValue((newId, archived.UserId), out var landing))
            {
                landing = result.Item is { } item ? Land(item, archived.UserId, views) : new Landing(newId, null, null);
                landings[(newId, archived.UserId)] = landing;
            }

            rows.Add((archived.Id, archived.Seq, row, landing, result));
        }

        if (rows.Count == 0)
        {
            return [];
        }

        var now = Now();
        var archive = _detached().ArchiveOf(this);
        var superseded = 0;
        var (outcome, restored) = await _store.WriteAsync(
            w =>
            {
                var written = new WriteOutcome();
                var back = new List<string>();
                superseded = 0;

                // The lines as they are now, under the store's lock that the users' lifecycle writes the archive under too.
                var lines = archive.Read().Records.ToDictionary(r => r.Id, r => r.Seq, StringComparer.Ordinal);
                foreach (var (id, seq, row, target, result) in rows)
                {
                    if (w.Get(row.Id) is not null || !lines.TryGetValue(id, out var lineSeq) || lineSeq != seq || w.HasTombstone(row.Id))
                    {
                        continue;
                    }

                    // Its member's rating of the item is as new or newer: back, it would only be detached again as Ambiguous.
                    if (w.GetAttached(row.UserId, target.Id) is { } other && other.Id != row.Id && row.UpdatedUtc <= other.UpdatedUtc)
                    {
                        superseded++;
                        continue;
                    }

                    // Back as it was archived (detached), then attached as a resolver's relink is.
                    w.Upsert(row);
                    var attached = result.Source == MatchSource.Journal && result.Chain?.Last is { } last ? last.Utc : now;
                    if (Attach(w, row, target.Id, target.Identity ?? row.Identity with { ItemId = target.Id }, attached, now, written))
                    {
                        written.Moved.Add((row.Id, row.ItemId, target.Id, result.Strength.ToString(), result.Source.ToString()));
                    }

                    back.Add(id);
                }

                return (Ambiguous(w, written, now), (IReadOnlyList<string>)back);
            },
            cancellationToken).ConfigureAwait(false);
        LogMoves(outcome, "Reattach from the archive");
        LogAmbiguous(outcome);
        lock (_statusLock)
        {
            _archiveSuperseded = (now, superseded);
        }

        if (superseded > 0)
        {
            Logger.LogInformation("{Count} archived ratings stay in the archive: their members rated the items again since", superseded);
        }

        await NoteAmbiguousAsync(outcome.NewAmbiguous, cancellationToken).ConfigureAwait(false);
        return restored;
    }

    /// <inheritdoc />
    /// <remarks>None: no route purges through this owner.</remarks>
    public Task<string?> SnapshotBeforeAsync(string operation, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <inheritdoc />
    /// <remarks>Nothing: this owner deletes no detached rating.</remarks>
    public Task<int> PurgeDetachedAsync(DateTime? detachedBefore, CancellationToken cancellationToken) => Task.FromResult(0);

    private List<DetachedRecord> ToDetached(IReadOnlyList<RatingRecord> rows)
    {
        var known = new Dictionary<Guid, bool>();
        return rows.Where(r => r.DetachedUtc is not null).Select(r =>
        {
            if (!known.TryGetValue(r.UserId, out var isKnown))
            {
                isKnown = KnowsUser(r.UserId);
                known[r.UserId] = isKnown;
            }

            return new DetachedRecord
            {
                Id = r.Id.ToString("D", CultureInfo.InvariantCulture),
                UserId = isKnown ? r.UserId : null,
                Identity = r.Identity,
                AttachedUtc = r.AttachedSinceUtc,
                DetachedUtc = r.DetachedUtc!.Value
            };
        }).ToList();
    }

    private bool KnowsUser(Guid userId)
    {
        try
        {
            return userId != Guid.Empty && _users.GetUserById(userId) is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NoteLookupFailure(ex);
            Logger.LogDebug(ex, "Could not look up user {UserId}; their detached ratings are resolved without their view", userId);
            return false;
        }
    }

    // The startup re-resolution of the detached ratings, after the catch-up, with the ratings the
    // mass-detach guard holds by then (GetResolvable); a failure is logged and the daily maintenance tries
    // again.
    private async Task<IDictionary<string, object?>?> ResolveAtStartupAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await _detached().ResolveDetachedAsync(this, cancellationToken).ConfigureAwait(false);
            if (result.Relinked > 0)
            {
                Logger.LogInformation("At startup {Relinked} of {Checked} detached ratings were relinked", result.Relinked, result.Checked);
            }

            return result.ToDictionary();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "The detached ratings couldn't be re-resolved at startup; the daily maintenance tries again");
            return new Dictionary<string, object?>(StringComparer.Ordinal) { ["Error"] = ex.Message };
        }
    }
}
