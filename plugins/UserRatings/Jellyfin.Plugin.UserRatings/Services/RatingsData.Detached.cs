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
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Services;

/// <summary>
/// The detached list: its rows, Relink and Purge.
/// </summary>
internal sealed partial class RatingsData
{
    /// <summary>
    /// Lists the detached ratings (<c>GET Admin/Detached</c>), with up to five candidates each.
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="reason">Only this reason, or all.</param>
    /// <param name="startIndex">Rows to skip.</param>
    /// <param name="limit">Rows to return, at most 50.</param>
    /// <returns>The page.</returns>
    public QueryResult<UserRatingsDetachedDto> Detached(Guid? adminId, string? reason, int startIndex, int? limit)
    {
        if (reason is not null && !IsReason(reason))
        {
            throw PluginException.Invalid("reason must be Removed, Missing, Unmatched or Ambiguous.");
        }

        var start = Math.Max(0, startIndex);
        if (!HasAllLibraries(adminId))
        {
            return new QueryResult<UserRatingsDetachedDto>(start, 0, []);
        }

        var rows = _store.GetDetached().Where(r => reason is null || string.Equals(r.DetachReason, reason, StringComparison.Ordinal)).ToList();
        var page = rows.Skip(start).Take(Math.Clamp(limit ?? DetachedPageSize, 1, DetachedPageSize)).ToList();
        var former = _store.GetFormerUsers();
        return new QueryResult<UserRatingsDetachedDto>(start, rows.Count, page.Select(r => ToDto(r, former)).ToList());
    }

    /// <summary>
    /// Relinks a detached rating to an item (<c>POST Admin/Detached/{id}/Relink</c>).
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="ratingId">The rating.</param>
    /// <param name="itemId">The item.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer.</param>
    /// <returns>A task.</returns>
    public async Task RelinkAsync(Guid? adminId, Guid ratingId, Guid? itemId, CancellationToken cancellationToken)
    {
        if (itemId is not { } targetId || targetId == Guid.Empty)
        {
            throw PluginException.Invalid("The body must be {\"ItemId\": \"…\"}.");
        }

        var row = DetachedRow(adminId, ratingId);
        if (_library.GetItemById(targetId) is not { } item || !ItemAccess.IsRateable(item, _settings()))
        {
            throw PluginException.Invalid("That item wasn't found, or it can't be rated.");
        }

        if (_users.GetUserById(row.UserId) is { } member && !IdentityResolver.VisibleTo(_library, member)(item))
        {
            throw PluginException.Invalid("The member can't open that item, so the rating can't be moved there.");
        }

        _store.ThrowIfReadOnly();
        var identity = ItemIdentity.Capture(item, _library);
        await _store.WriteAsync(
            w =>
            {
                if (w.Get(ratingId) is not { DetachedUtc: not null } current)
                {
                    throw PluginException.NotFound(DetachedNotFoundMessage);
                }

                if (w.GetAttached(current.UserId, item.Id) is not null)
                {
                    throw new PluginException(PluginErrorKind.Conflict, "The member already has a rating on that item. Nothing was changed.") { Code = "AlreadyRated" };
                }

                var now = _clock.GetUtcNow().UtcDateTime;
                w.Upsert(current with { Identity = identity, DetachedUtc = null, DetachReason = null, AttachedUtc = now });
                w.AppendModerationLog(new ModerationLogRecord
                {
                    AtUtc = now,
                    ActorUserId = adminId,
                    Action = RatingValues.ModerationAction.Relink,
                    RatingId = current.Id,
                    TargetUserId = current.UserId,
                    ItemId = item.Id,
                    Details = JsonSerializer.Serialize(new Dictionary<string, string> { ["FromItemId"] = current.ItemId.ToString("N", CultureInfo.InvariantCulture) })
                });
                return 0;
            },
            cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Detached: rating {RatingId} relinked from {FromItemId} to {ItemId} by {AdminId}", ratingId, row.ItemId, item.Id, AdminActor.Of(adminId));
    }

    /// <summary>
    /// Purges a detached rating (<c>DELETE Admin/Detached/{id}</c>): a <c>purge</c> pre-operation snapshot, the row deleted
    /// with a <c>Purge</c> tombstone and a log row, then its archive lines and the checkpoint.
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="ratingId">The rating.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer.</param>
    /// <returns>The safety snapshot's name.</returns>
    public async Task<string?> PurgeAsync(Guid? adminId, Guid ratingId, CancellationToken cancellationToken)
    {
        var row = DetachedRow(adminId, ratingId);
        _store.ThrowIfReadOnly();
        var view = _archivedLines.Look();
        var snapshot = await _store.PreOpSnapshotAsync(SnapshotOperations.Purge, cancellationToken).ConfigureAwait(false);
        var recorded = await _store.WriteAsync(
            w =>
            {
                if (w.Get(ratingId) is not { DetachedUtc: not null } current)
                {
                    throw PluginException.NotFound(DetachedNotFoundMessage);
                }

                // Never older than the row: a restore keeps the purge.
                var now = RatingsService.WriteTimeAfter(_clock.GetUtcNow().UtcDateTime, current.UpdatedUtc);
                w.Delete(current.Id, RatingValues.DeletedBy.Purge, now);
                w.AppendModerationLog(new ModerationLogRecord
                {
                    AtUtc = now,
                    ActorUserId = adminId,
                    Action = RatingValues.ModerationAction.Purge,
                    RatingId = current.Id,
                    TargetUserId = current.UserId,
                    ItemId = current.ItemId,
                    Details = string.Create(CultureInfo.InvariantCulture, $"{{\"Stars\":{(current.Stars2 is null ? 0 : 1)},\"Reviews\":{(current.ReviewText is null ? 0 : 1)}}}")
                });
                return ArchivedLinePurges.Record(w, view, [current.Id]);
            },
            cancellationToken).ConfigureAwait(false);
        await AfterDeletionAsync(recorded, "the purge of rating " + ratingId.ToString("N", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        _logger.LogInformation("Detached: rating {RatingId} of user {UserId} purged by {AdminId} (snapshot {Snapshot})", ratingId, row.UserId, AdminActor.Of(adminId), snapshot is null ? "none" : Path.GetFileName(snapshot));
        return snapshot is null ? null : Path.GetFileName(snapshot);
    }

    /// <summary>
    /// After rows were deleted: the archive's lines of their ratings, then the checkpoint (a rewrite that fails stays pending).
    /// </summary>
    /// <param name="recorded">The archive purges recorded.</param>
    /// <param name="what">What deleted them, for the log.</param>
    /// <returns>A task.</returns>
    public async Task AfterDeletionAsync(int recorded, string what)
    {
        await _archivedLines.RunAfterCommitAsync(recorded, what).ConfigureAwait(false);
        RatingsCheckpoint.RequestAfter(_store, _logger, what);
    }

    private RatingRecord DetachedRow(Guid? adminId, Guid ratingId)
        => HasAllLibraries(adminId) && _store.Get(ratingId) is { DetachedUtc: not null } row ? row : throw PluginException.NotFound(DetachedNotFoundMessage);

    private UserRatingsDetachedDto ToDto(RatingRecord row, IReadOnlyDictionary<Guid, string> former)
    {
        var member = _users.GetUserById(row.UserId);
        var name = member?.Username ?? (former.TryGetValue(row.UserId, out var formerName) ? formerName : "Deleted user");
        var candidates = new List<UserRatingsDetachedCandidateDto>();
        try
        {
            var result = _resolver().Resolve(row.Identity, RelinkPolicy.Default, isVisible: member is null ? null : IdentityResolver.VisibleTo(_library, member));
            var items = result.Candidates.Select(c => (c.Item, Strength: c.Strength.ToString())).ToList();
            if (result.Item is { } hit && items.All(c => c.Item.Id != hit.Id))
            {
                items.Insert(0, (hit, result.Strength.ToString()));
            }

            foreach (var (item, strength) in items.Take(MaxCandidates))
            {
                var identity = ItemIdentity.Capture(item, _library);
                candidates.Add(new UserRatingsDetachedCandidateDto
                {
                    ItemId = item.Id,
                    Name = item.Name ?? string.Empty,
                    Kind = identity.Kind,
                    Year = identity.Year,
                    SeriesName = identity.SeriesName,
                    Strength = strength,
                    MemberRatesIt = _store.GetAttached(row.UserId, item.Id) is not null
                });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Detached: the candidates of rating {RatingId} couldn't be found", row.Id);
        }

        return new UserRatingsDetachedDto
        {
            Id = row.Id,
            UserId = row.UserId,
            UserName = name,
            ItemId = row.ItemId,
            Kind = row.Identity.Kind,
            Name = row.Identity.Name,
            Year = row.Identity.Year,
            SeriesName = row.Identity.SeriesName,
            Season = row.Identity.Season,
            Episode = row.Identity.Episode,
            Stars = row.Stars2 is { } s ? s / 2.0 : null,
            HasReview = row.ReviewText is not null,
            DetachedUtc = row.DetachedUtc!.Value,
            DetachReason = row.DetachReason ?? RatingValues.DetachReason.Missing,
            Candidates = candidates
        };
    }
}
