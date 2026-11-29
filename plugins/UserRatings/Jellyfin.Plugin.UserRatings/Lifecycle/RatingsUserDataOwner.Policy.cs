using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Services;
using Jellyfin.Plugin.UserRatings.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Lifecycle;

/// <summary>
/// A deleted user's ratings: the deleted-user policy and the former members' names.
/// </summary>
internal sealed partial class RatingsUserDataOwner
{
    /// <inheritdoc />
    public async Task<int> HandleUserDeletedAsync(Guid userId, DeletedUserPolicy policy, CancellationToken cancellationToken)
    {
        if (userId == Guid.Empty)
        {
            return 0;
        }

        // A store that turned read-only since the kit looked is a failure, never "done".
        _store.ThrowIfReadOnly();
        var archive = policy == DeletedUserPolicy.KeepAsOrphan ? TryArchive() : ArchiveToWrite();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var outcome = await _store.WriteAsync(w => ApplyPolicy(w, userId, policy, now, archive), cancellationToken).ConfigureAwait(false);
        if (outcome == PolicyOutcome.None)
        {
            return 0;
        }

        // Committed, the tombstones with it: now the archive's rewrite it recorded, then the write-ahead log's checkpoint.
        if (archive is not null && policy is DeletedUserPolicy.Delete or DeletedUserPolicy.Anonymize)
        {
            await RunPendingPurgesAsync(cancellationToken).ConfigureAwait(false);
        }

        RatingsCheckpoint.RequestAfter(_store, _logger, "the deleted-user policy " + policy + " of user " + userId.ToString("N"));

        if (CurrentTally.Value is { } tally)
        {
            tally.Archived += outcome.Archived;
        }

        switch (policy)
        {
            case DeletedUserPolicy.Delete:
                _logger.LogInformation("Deleted user {UserId} (Delete): {Ratings} ratings deleted with tombstones, {Reviews} of them with reviews, and {Archived} archived ones", userId, outcome.Ratings, outcome.Reviews, outcome.Archived);
                return outcome.Ratings + outcome.Archived;
            case DeletedUserPolicy.Anonymize:
                _logger.LogInformation("Deleted user {UserId} (Anonymize): {Ratings} ratings and {Archived} archived ones kept as former member {FormerUserId}", userId, outcome.Ratings, outcome.Archived, outcome.FormerUserId);
                return outcome.Ratings + outcome.Archived;
            default:
                _logger.LogInformation("Deleted user {UserId} (KeepAsOrphan): {Ratings} ratings and {Archived} archived ones kept under the id, counted nowhere", userId, outcome.Ratings, outcome.Archived);
                return 0;
        }
    }

    /// <summary>
    /// The name of the next former member: "Former member" while no former member has it, otherwise "Former member N" with
    /// the lowest N from 2 that none has.
    /// </summary>
    /// <param name="taken">The former members' names.</param>
    /// <returns>The name.</returns>
    internal static string NextFormerMemberName(IEnumerable<string> taken)
    {
        ArgumentNullException.ThrowIfNull(taken);
        var names = taken.ToHashSet(StringComparer.Ordinal);
        if (!names.Contains(FormerMemberName))
        {
            return FormerMemberName;
        }

        for (var n = 2; ; n++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"{FormerMemberName} {n}");
            if (!names.Contains(name))
            {
                return name;
            }
        }
    }

    private PolicyOutcome ApplyPolicy(IRatingsWriter w, Guid userId, DeletedUserPolicy policy, DateTime now, ArchiveAccess? archive)
    {
        var formers = w.GetFormerUsers();
        if (formers.ContainsKey(userId))
        {
            return PolicyOutcome.None;
        }

        var rows = w.GetByUser(userId);
        var pending = PendingPurgesOf(w.GetMeta(ArchivePurgesKey));
        var archived = archive is null ? [] : OfUser(archive.Archive.Read(), userId, pending);
        if (rows.Count == 0 && archived.Count == 0)
        {
            return PolicyOutcome.None;
        }

        var reviews = rows.Count(r => r.ReviewText is not null);
        var detached = rows.Count(r => r.DetachedUtc is not null);
        Guid? formerId = null;
        string action;
        switch (policy)
        {
            case DeletedUserPolicy.Delete:
                // Each tombstone no older than its rating: a restore keeps it.
                foreach (var row in rows)
                {
                    w.Delete(row.Id, RatingValues.DeletedBy.UserDeleted, RatingsService.WriteTimeAfter(now, row.UpdatedUtc));
                }

                foreach (var record in archived)
                {
                    if (Guid.TryParse(record.Id, out var ratingId))
                    {
                        w.AddTombstone(ratingId, userId, record.Identity.ItemId, RatingValues.DeletedBy.UserDeleted, RatingsService.WriteTimeAfter(now, ArchivedRating.FromArchive(record)?.UpdatedUtc));
                    }
                }

                action = RatingValues.ModerationAction.UserDeleted;
                break;
            case DeletedUserPolicy.Anonymize:
                var id = Guid.NewGuid();
                while (id == Guid.Empty || id == userId || formers.ContainsKey(id))
                {
                    id = Guid.NewGuid();
                }

                w.AddFormerUser(id, userId, NextFormerMemberName(formers.Values), now);
                foreach (var row in rows)
                {
                    w.Upsert(row with { UserId = id });
                }

                formerId = id;
                action = RatingValues.ModerationAction.UserAnonymized;
                break;
            default:
                // Applied again (the admin's Apply on the listed orphan): nothing changes, so nothing is logged, even
                // when a moderator logged something about the user since.
                if (w.HasModerationAction(userId, RatingValues.ModerationAction.UserOrphaned))
                {
                    return PolicyOutcome.None;
                }

                action = RatingValues.ModerationAction.UserOrphaned;
                break;
        }

        var details = formerId is { } former
            ? string.Create(CultureInfo.InvariantCulture, $"{{\"Ratings\":{rows.Count},\"Reviews\":{reviews},\"Detached\":{detached},\"Archived\":{archived.Count},\"FormerUserId\":\"{former:N}\"}}")
            : string.Create(CultureInfo.InvariantCulture, $"{{\"Ratings\":{rows.Count},\"Reviews\":{reviews},\"Detached\":{detached},\"Archived\":{archived.Count}}}");
        w.AppendModerationLog(new ModerationLogRecord { AtUtc = now, Action = action, TargetUserId = userId, Details = details });

        if (policy is DeletedUserPolicy.Delete or DeletedUserPolicy.Anonymize)
        {
            var names = Parse(w.GetMeta(KnownUsersKey));
            var next = names.Without(userId);
            if (!ReferenceEquals(next, names))
            {
                w.SetMeta(KnownUsersKey, Serialize(next));
            }
        }

        // The archive's rewrite after the commit: recorded here, so the tombstones exist first and one
        // that fails is run again daily. Both take the user's lines and every line of the user's rating ids (live and
        // archived: an earlier line under another id of the member's, a remap's, goes too, for Anonymize
        // too); Anonymize keeps the lines it re-appends under the former member (inside the transaction, last:
        // if they can't be written, nothing of the policy is), whom the kit resolves without a view.
        var ratingIds = rows.Select(r => r.Id).Concat(archived.Select(r => Guid.TryParse(r.Id, out var id) ? id : Guid.Empty)).Where(id => id != Guid.Empty).ToList();
        if (archive is not null && policy == DeletedUserPolicy.Delete)
        {
            w.SetMeta(ArchivePurgesKey, SerializePending(WithPending(pending, userId, ratingIds)));
        }
        else if (archive is not null && formerId is { } anonymous)
        {
            if (archived.Count > 0)
            {
                WriteArchive(() => archive.Archive.Append(archived.Select(r => Rekeyed(r, anonymous, known: false)).ToList()));
            }

            w.SetMeta(ArchivePurgesKey, SerializePending(WithPending(pending, userId, ratingIds, anonymous)));
        }

        return new PolicyOutcome(rows.Count, reviews, formerId, archived.Count);
    }

    private sealed record PolicyOutcome(int Ratings, int Reviews, Guid? FormerUserId, int Archived)
    {
        public static PolicyOutcome None { get; } = new(0, 0, null, 0);
    }
}
