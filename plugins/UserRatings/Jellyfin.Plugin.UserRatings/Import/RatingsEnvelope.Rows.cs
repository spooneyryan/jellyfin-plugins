using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Lifecycle;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Import;

/// <summary>
/// The envelope's rows as an import reads and plans them: the parsed file, its rows, the plan and its outcome.
/// </summary>
internal sealed partial class RatingsEnvelope
{
    // A row's item: where it attaches (null: stored detached) and the identity it keeps.
    private sealed record Target(Guid? ItemId, IdentitySnapshot Identity, string Outcome);

    // What the write did, and the archived ratings it adds after the commit.
    private sealed record Applied(ImportCounts Counts, List<string> Notes, string PlanToken, IReadOnlyDictionary<string, int> Outcomes, int ArchivePurges, ArchiveImportResult Archive, IReadOnlyList<ArchivedRecord> ArchiveToAdd);

    // One entry of the export's Archive, read outside the writer lock: null parts when it is unusable (the reason is in
    // the report's UnusableRows), its review normalised and its names cleaned when it is usable (ImportRowRules).
    private sealed record ArchiveRow(ExportedArchivedRecord? Entry, ArchivedRating? Rating, IdentitySnapshot? Snapshot)
    {
        public static List<ArchiveRow> ReadAll(IReadOnlyList<JsonObject> records, ImportUnusableRows unusable)
        {
            var rows = new List<ArchiveRow>(records.Count);
            var ids = new HashSet<Guid>();
            for (var i = 0; i < records.Count; i++)
            {
                var json = records[i];
                var entry = json is null ? null : DetachedRecords.ReadExported(json);
                ArchivedRating? rating;
                IdentitySnapshot? identity;
                string? reason = null;
                try
                {
                    rating = entry?.Record.Deserialize<ArchivedRating>(ImportJson.Options);
                    identity = entry?.Record["Identity"]?.Deserialize<IdentitySnapshot>(ImportJson.Options);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
                {
                    rating = null;
                    identity = null;
                    reason = ImportRowRules.Unreadable(ex);
                }

                if (rating is not null)
                {
                    var review = rating.ReviewText;
                    reason = ImportRowRules.Rating(rating.Id, rating.UserId, ref identity, rating.Stars2, ref review, rating.EditCount, rating.Origin, rating.CreatedUtc, rating.UpdatedUtc, rating.DetachReason)
                        ?? (rating.DetachedUtc == default ? "It has no DetachedUtc." : null)
                        ?? (ids.Add(rating.Id) ? null : "Another archived rating in the file has the same Id.");
                    rating.ReviewText = review;
                }

                if (entry is null || rating is null || identity is null || reason is not null)
                {
                    unusable.Add("Archive", i, json, "Id", reason ?? ImportRowRules.Unreadable(null));
                    rows.Add(new ArchiveRow(null, null, null));
                }
                else
                {
                    rows.Add(new ArchiveRow(entry, rating, identity));
                }
            }

            return rows;
        }
    }

    // The plan's token: the file, the mode, the matching, every user mapped and every row's decision, in order.
    private sealed class Plan
    {
        private readonly StringBuilder _text = new();

        public Plan(string fileHash, ImportRequest request)
            => _text.Append("ur-import/1|").Append(fileHash).Append('|').Append(request.Mode).Append('|').Append(request.MapUsersBy).Append('\n');

        public void Add(string kind, Guid id, string outcome, Guid? itemId)
            => _text.Append(kind).Append(':').Append(id.ToString("N", CultureInfo.InvariantCulture)).Append(':').Append(outcome).Append(':')
                .Append(itemId?.ToString("N", CultureInfo.InvariantCulture)).Append('\n');

        public string Token(ImportUserMap users)
        {
            foreach (var (from, to) in users.Map.OrderBy(p => p.Key))
            {
                _text.Append("U:").Append(from.ToString("N", CultureInfo.InvariantCulture)).Append(':').Append(to.ToString("N", CultureInfo.InvariantCulture)).Append('\n');
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_text.ToString())).AsSpan(0, 16)).ToLowerInvariant();
        }
    }

    // The envelope's Data, read row by row: a row that breaks one of the store's rules is left
    // out with its reason (ImportRowRules), never failing the whole import at the write; a usable rating's review is
    // normalised as a member's write is, and its item's names cleaned.
    private sealed class Parsed
    {
        public List<ExportRating> Ratings { get; } = [];

        public List<FormerUserRecord> FormerUsers { get; } = [];

        public List<ModerationLogRecord> ModerationLog { get; } = [];

        public List<ImportLedgerRecord> Ledger { get; } = [];

        public List<TombstoneRecord> Tombstones { get; } = [];

        public ImportUnusableRows Unusable { get; } = new();

        public static Parsed Read(JsonObject data)
        {
            var parsed = new Parsed();
            var ids = new HashSet<Guid>();
            foreach (var (row, index, node) in parsed.Rows<ExportRating>(data, "Ratings", "Id"))
            {
                var identity = (IdentitySnapshot?)row.Identity;
                var review = row.ReviewText;
                var reason = ImportRowRules.Rating(row.Id, row.UserId, ref identity, row.Stars2, ref review, row.EditCount, row.Origin, row.CreatedUtc, row.UpdatedUtc, row.DetachReason)
                    ?? ((row.DetachedUtc is null) != (row.DetachReason is null) || row.DetachedUtc == default(DateTime)
                        ? "A detached rating has both its DetachedUtc and its DetachReason, an attached one neither."
                        : null)
                    ?? (ids.Add(row.Id) ? null : "Another rating in the file has the same Id.");
                if (reason is not null)
                {
                    parsed.Unusable.Add("Ratings", index, node, "Id", reason);
                    continue;
                }

                parsed.Ratings.Add(row with { Identity = identity!, ReviewText = review });
            }

            var formerIds = new HashSet<Guid>();
            foreach (var (row, index, node) in parsed.Rows<FormerUserRecord>(data, "FormerUsers", "Id"))
            {
                var former = row;
                var reason = ImportRowRules.FormerUser(ref former) ?? (formerIds.Add(former.Id) ? null : "Another former member in the file has the same Id.");
                parsed.Keep(parsed.FormerUsers, former, reason, ("FormerUsers", "Id"), index, node);
            }

            var tombstoneIds = new HashSet<Guid>();
            foreach (var (row, index, node) in parsed.Rows<TombstoneRecord>(data, "Tombstones", "RatingId"))
            {
                var reason = ImportRowRules.Tombstone(row) ?? (tombstoneIds.Add(row.RatingId) ? null : "Another tombstone in the file has the same RatingId.");
                parsed.Keep(parsed.Tombstones, row, reason, ("Tombstones", "RatingId"), index, node);
            }

            foreach (var (row, index, node) in parsed.Rows<ExportLogRow>(data, "ModerationLog", "Id"))
            {
                parsed.Keep(parsed.ModerationLog, row.ToRecord(), ImportRowRules.LogRow(row.Action, row.AtUtc), ("ModerationLog", "Id"), index, node);
            }

            var ledgerRows = new List<ExportLedgerRow>();
            foreach (var (row, index, node) in parsed.Rows<ExportLedgerRow>(data, "ImportLedgerRows", "SourceKey"))
            {
                parsed.Keep(ledgerRows, row, ImportRowRules.Ledger(row.Source, row.SourceKey, row.RatingId), ("ImportLedgerRows", "SourceKey"), index, node);
            }

            var byKey = ledgerRows.ToLookup(r => (r.Source, r.SourceKey), r => r.RatingId);
            foreach (var (row, index, node) in parsed.Rows<ExportLedger>(data, "ImportLedger", "SourceKey"))
            {
                parsed.Keep(parsed.Ledger, new ImportLedgerRecord(row.Source, row.SourceKey, row.SourceUpdatedUtc, row.ImportedUtc, byKey[(row.Source, row.SourceKey)].ToList()), ImportRowRules.Ledger(row.Source, row.SourceKey), ("ImportLedger", "SourceKey"), index, node);
            }

            return parsed;
        }

        private void Keep<T>(List<T> into, T row, string? reason, (string Name, string IdProperty) table, int index, JsonNode? node)
        {
            if (reason is null)
            {
                into.Add(row);
            }
            else
            {
                Unusable.Add(table.Name, index, node, table.IdProperty, reason);
            }
        }

        // The table's rows this version can read, with their index and node; one it can't read is left out, with its reason.
        private IEnumerable<(T Row, int Index, JsonNode? Node)> Rows<T>(JsonObject data, string name, string idProperty)
            where T : class
        {
            if (data[name] is not JsonArray array)
            {
                yield break;
            }

            for (var i = 0; i < array.Count; i++)
            {
                var node = array[i];
                T? row;
                Exception? error = null;
                try
                {
                    row = node?.Deserialize<T>(ImportJson.Options);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
                {
                    row = null;
                    error = ex;
                }

                if (row is null)
                {
                    Unusable.Add(name, i, node, idProperty, node is null ? "The row is empty." : ImportRowRules.Unreadable(error));
                    continue;
                }

                yield return (row, i, node);
            }
        }
    }

    // A rating in the export: stars as decimals, the identity as captured.
    private sealed record ExportRating
    {
        public Guid Id { get; init; }

        public Guid UserId { get; init; }

        public string? UserName { get; init; }

        public Guid ItemId { get; init; }

        public IdentitySnapshot Identity { get; init; } = null!;

        public double? Stars { get; init; }

        public string? ReviewText { get; init; }

        public bool IsSpoiler { get; init; }

        public DateTime CreatedUtc { get; init; }

        public DateTime UpdatedUtc { get; init; }

        public DateTime? ReviewUpdatedUtc { get; init; }

        public int EditCount { get; init; }

        public string? Origin { get; init; }

        public DateTime? DetachedUtc { get; init; }

        public string? DetachReason { get; init; }

        public DateTime? AttachedUtc { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        public int? Stars2 => Stars is { } s ? (int)Math.Round(s * 2, MidpointRounding.AwayFromZero) : null;

        public static ExportRating Of(RatingRecord r, string? userName) => new()
        {
            Id = r.Id,
            UserId = r.UserId,
            UserName = userName,
            ItemId = r.ItemId,
            Identity = r.Identity,
            Stars = r.Stars2 is { } s ? s / 2.0 : null,
            ReviewText = r.ReviewText,
            IsSpoiler = r.IsSpoiler,
            CreatedUtc = r.CreatedUtc,
            UpdatedUtc = r.UpdatedUtc,
            ReviewUpdatedUtc = r.ReviewUpdatedUtc,
            EditCount = r.EditCount,
            Origin = r.Origin,
            DetachedUtc = r.DetachedUtc,
            DetachReason = r.DetachReason,
            AttachedUtc = r.AttachedUtc
        };
    }

    private sealed record ExportLogRow
    {
        public long Id { get; init; }

        public DateTime AtUtc { get; init; }

        public Guid? ActorUserId { get; init; }

        public string Action { get; init; } = string.Empty;

        public Guid? RatingId { get; init; }

        public Guid? TargetUserId { get; init; }

        public Guid? ItemId { get; init; }

        public string? Reason { get; init; }

        public string? Details { get; init; }

        public static ExportLogRow Of(ModerationLogRecord r) => new()
        {
            Id = r.Id,
            AtUtc = r.AtUtc,
            ActorUserId = r.ActorUserId,
            Action = r.Action,
            RatingId = r.RatingId,
            TargetUserId = r.TargetUserId,
            ItemId = r.ItemId,
            Reason = r.Reason,
            Details = r.Details
        };

        public ModerationLogRecord ToRecord() => new()
        {
            AtUtc = AtUtc,
            ActorUserId = ActorUserId,
            Action = Action,
            RatingId = RatingId,
            TargetUserId = TargetUserId,
            ItemId = ItemId,
            Reason = Reason,
            Details = Details
        };
    }

    private sealed record ExportLedger(string Source, string SourceKey, DateTime SourceUpdatedUtc, DateTime ImportedUtc);

    private sealed record ExportLedgerRow(string Source, string SourceKey, Guid RatingId);
}
