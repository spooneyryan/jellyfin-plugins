using System;
using System.Collections.Generic;
using System.Globalization;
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
/// Remap by name: the unknown users' ratings given to the users with their last-seen names.
/// </summary>
internal sealed partial class RatingsUserDataOwner
{
    /// <inheritdoc />
    public async Task<int> RemapUsersAsync(IReadOnlyDictionary<Guid, Guid> map, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(map);
        var pairs = map.Where(p => p.Key != Guid.Empty && p.Value != Guid.Empty && p.Key != p.Value).ToList();
        if (pairs.Count == 0)
        {
            return 0;
        }

        _store.ThrowIfReadOnly();
        var archive = ArchiveToWrite();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var outcome = await _store.WriteAsync(
            w =>
            {
                var formers = w.GetFormerUsers();
                var contents = archive?.Archive.Read();
                var pending = PendingPurgesOf(w.GetMeta(ArchivePurgesKey));
                var result = new RemapOutcome();
                var rekeyed = new List<ArchivedRecord>();
                foreach (var (oldId, newId) in pairs)
                {
                    if (formers.ContainsKey(oldId) || formers.ContainsKey(newId))
                    {
                        continue;
                    }

                    var moved = 0;
                    var conflicts = result.Conflicts.Count;
                    foreach (var row in w.GetByUser(oldId))
                    {
                        var moving = row with { UserId = newId };
                        if (row.DetachedUtc is null && w.GetAttached(newId, row.ItemId) is { } other)
                        {
                            // The conflict rule: the newer stays attached, the one already there on a tie.
                            if (row.UpdatedUtc > other.UpdatedUtc)
                            {
                                w.Upsert(other with { DetachedUtc = now, DetachReason = RatingValues.DetachReason.Ambiguous });
                                result.Conflicts.Add((other.Id, row.ItemId, row.Id));
                            }
                            else
                            {
                                moving = moving with { DetachedUtc = now, DetachReason = RatingValues.DetachReason.Ambiguous };
                                result.Conflicts.Add((row.Id, row.ItemId, other.Id));
                            }
                        }

                        w.Upsert(moving);
                        moved++;
                    }

                    // The archived ones under the new id (a member the server knows: the kit resolves them in its view).
                    var archived = contents is null ? [] : OfUser(contents, oldId, pending);
                    rekeyed.AddRange(archived.Select(a => Rekeyed(a, newId, known: true)));
                    if (moved + archived.Count == 0)
                    {
                        continue;
                    }

                    result.Moved += moved + archived.Count;
                    result.Archived += archived.Count;
                    w.AppendModerationLog(new ModerationLogRecord
                    {
                        AtUtc = now,
                        Action = RatingValues.ModerationAction.UserRemapped,
                        TargetUserId = oldId,
                        Details = string.Create(CultureInfo.InvariantCulture, $"{{\"NewUserId\":\"{newId:N}\",\"Ratings\":{moved},\"Archived\":{archived.Count},\"Ambiguous\":{result.Conflicts.Count - conflicts}}}")
                    });
                }

                if (result.Conflicts.Count > 0)
                {
                    w.SetMeta(RatingsLibraryConsumer.AmbiguousUtcKey, FormatTime(now));
                }

                var names = Parse(w.GetMeta(KnownUsersKey));
                var next = names.Remap(map);
                if (!ReferenceEquals(next, names))
                {
                    w.SetMeta(KnownUsersKey, Serialize(next));
                }

                // The archive last, inside the transaction: if it can't be written, nothing of the remap is.
                if (rekeyed.Count > 0)
                {
                    WriteArchive(() => archive!.Archive.Append(rekeyed));
                }

                return result;
            },
            cancellationToken).ConfigureAwait(false);

        foreach (var (detached, itemId, kept) in outcome.Conflicts)
        {
            _logger.LogDebug("Remap by name: rating {RatingId} on item {ItemId} detached as Ambiguous; the member's rating {KeptId} there is newer", detached, itemId, kept);
        }

        if (outcome.Conflicts.Count > 0)
        {
            _logger.LogInformation(
                "Remap by name: {Count} ratings detached as Ambiguous, their member's rating there newer: {RatingIds}",
                outcome.Conflicts.Count,
                RatingsLibraryConsumer.FirstIds(outcome.Conflicts.Select(c => c.Detached)));
        }

        if (CurrentTally.Value is { } tally)
        {
            tally.Ambiguous += outcome.Conflicts.Count;
            tally.Archived += outcome.Archived;
        }

        _logger.LogInformation("Remap by name: {Ratings} ratings of {Users} user ids moved ({Archived} of them archived), {Ambiguous} detached as Ambiguous", outcome.Moved, pairs.Count, outcome.Archived, outcome.Conflicts.Count);
        await ReportAmbiguousAsync(outcome.Conflicts.Count, cancellationToken).ConfigureAwait(false);
        return outcome.Moved;
    }

    /// <summary>
    /// Counts the Ambiguous rows a remap would make (its dry run's answer): the old ids' attached
    /// ratings on items the new ids rated too. A former member's are left out, as the remap leaves them.
    /// </summary>
    /// <param name="map">Old id to new id.</param>
    /// <returns>The count.</returns>
    public int CountRemapConflicts(IReadOnlyDictionary<Guid, Guid> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return map.Sum(p => CountRemapConflicts(p.Key, p.Value));
    }

    /// <inheritdoc />
    /// <remarks>The old id's attached ratings on items the new id rated too, each of which the remap would detach (the older
    /// one) as Ambiguous; the kit hashes it into the remap's plan token, so one that turned up
    /// since the dry run makes the real run 409. 0 for a former member, as the remap leaves them.</remarks>
    public int CountRemapConflicts(Guid oldId, Guid newId)
    {
        if (oldId == newId || oldId == Guid.Empty || newId == Guid.Empty)
        {
            return 0;
        }

        var formers = _store.GetFormerUsers();
        if (formers.ContainsKey(oldId) || formers.ContainsKey(newId))
        {
            return 0;
        }

        var taken = _store.GetAttachedForUser(newId).Select(r => r.ItemId).ToHashSet();
        return _store.GetAttachedForUser(oldId).Count(r => taken.Contains(r.ItemId));
    }

    /// <summary>
    /// Counts the archived ratings a remap would move (its dry run's <c>ArchivedRecords</c>): the
    /// old ids' archived ratings, a former member's left out as the remap leaves them, and those of a rewrite still pending.
    /// </summary>
    /// <param name="map">Old id to new id.</param>
    /// <returns>The count.</returns>
    /// <exception cref="PluginException">503 while the archive can't be read.</exception>
    public int CountRemapArchived(IReadOnlyDictionary<Guid, Guid> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var pairs = map.Where(p => p.Key != Guid.Empty && p.Value != Guid.Empty && p.Key != p.Value).ToList();
        if (pairs.Count == 0)
        {
            return 0;
        }

        var contents = ArchiveForCounts();
        var formers = _store.GetFormerUsers();
        var pending = PendingPurgesOf(_store.GetMeta(ArchivePurgesKey));
        return pairs.Where(p => !formers.ContainsKey(p.Key) && !formers.ContainsKey(p.Value)).Sum(p => OfUser(contents, p.Key, pending).Count);
    }

    // An archived rating under another member: the line's UserId (null for a former member, whom the kit resolves without a
    // view, as ArchivedRating.ToArchive writes it) and the record's.
    private static ArchivedRecord Rekeyed(ArchivedRecord record, Guid userId, bool known)
    {
        var json = (JsonObject)record.Record.DeepClone();
        json["UserId"] = JsonValue.Create(userId);
        return record with { UserId = known ? userId : null, Record = json };
    }

    private async Task ReportAmbiguousAsync(int count, CancellationToken cancellationToken)
    {
        if (count <= 0 || _lifecycle is null)
        {
            return;
        }

        try
        {
            await _lifecycle().ReportAmbiguousAsync(count, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The Activity Log entry for {Count} ratings a remap detached as Ambiguous couldn't be written", count);
        }
    }

    private sealed class RemapOutcome
    {
        public int Moved { get; set; }

        public int Archived { get; set; }

        public List<(Guid Detached, Guid ItemId, Guid Kept)> Conflicts { get; } = [];
    }
}
