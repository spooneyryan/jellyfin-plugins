using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.UserRatings.Domain;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.UserRatings.Storage;

/// <summary>
/// The statements over whole tables: the snapshot's and the counts' table lists, an envelope Replace's wipe, counts.
/// </summary>
internal static partial class RatingsSql
{
    /// <summary>
    /// Reads every table of a snapshot file (a restore's safety snapshot), on a connection of its own.
    /// </summary>
    /// <param name="path">The snapshot's path.</param>
    /// <param name="warnings">Where a stored value read tolerantly is reported.</param>
    /// <returns>The tables.</returns>
    public static RatingsTables SnapshotTables(string path, RatingsRowWarnings? warnings)
    {
        // Read only, unpooled: the file is closed when this returns, so the snapshot's rotation can delete it.
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return Tables(connection, warnings);
    }

    /// <summary>
    /// Reads every table an export holds in one read transaction, so the tables agree with each other.
    /// </summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="warnings">Where a stored value read tolerantly is reported.</param>
    /// <returns>The tables.</returns>
    public static RatingsTables Tables(SqliteConnection connection, RatingsRowWarnings? warnings)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        var ratings = Ratings(connection, transaction, warnings, "ORDER BY Id;");
        var former = new List<FormerUserRecord>();
        using (var command = Command(connection, transaction, "SELECT Id, OriginalUserId, DisplayName, DeletedUtc, Origin FROM FormerUsers ORDER BY Id;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                former.Add(new FormerUserRecord(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2), ParseTime(reader.GetString(3))) { Origin = reader.GetString(4) });
            }
        }

        var log = new List<ModerationLogRecord>();
        using (var command = Command(connection, transaction, "SELECT Id, AtUtc, ActorUserId, Action, RatingId, TargetUserId, ItemId, Reason, Details FROM ModerationLog ORDER BY Id;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                log.Add(new ModerationLogRecord
                {
                    Id = reader.GetInt64(0),
                    AtUtc = ParseTime(reader.GetString(1)),
                    ActorUserId = ParseId(reader, 2),
                    Action = reader.GetString(3),
                    RatingId = ParseId(reader, 4),
                    TargetUserId = ParseId(reader, 5),
                    ItemId = ParseId(reader, 6),
                    Reason = reader.IsDBNull(7) ? null : reader.GetString(7),
                    Details = reader.IsDBNull(8) ? null : reader.GetString(8)
                });
            }
        }

        var rowsByKey = new Dictionary<(string Source, string Key), List<Guid>>();
        using (var command = Command(connection, transaction, "SELECT Source, SourceKey, RatingId FROM ImportLedgerRows ORDER BY Source, SourceKey, RatingId;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var key = (reader.GetString(0), reader.GetString(1));
                if (!rowsByKey.TryGetValue(key, out var ids))
                {
                    rowsByKey[key] = ids = [];
                }

                ids.Add(Guid.Parse(reader.GetString(2)));
            }
        }

        var ledger = new List<ImportLedgerRecord>();
        using (var command = Command(connection, transaction, "SELECT Source, SourceKey, SourceUpdatedUtc, ImportedUtc FROM ImportLedger ORDER BY Source, SourceKey;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var key = (reader.GetString(0), reader.GetString(1));
                ledger.Add(new ImportLedgerRecord(key.Item1, key.Item2, ParseTime(reader.GetString(2)), ParseTime(reader.GetString(3)), rowsByKey.GetValueOrDefault(key) ?? []));
            }
        }

        var tombstones = new List<TombstoneRecord>();
        using (var command = Command(connection, transaction, "SELECT RatingId, UserId, ItemId, DeletedUtc, DeletedBy, Origin FROM Tombstones ORDER BY RatingId;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                tombstones.Add(new TombstoneRecord(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)), ParseTime(reader.GetString(3)), reader.GetString(4)) { Origin = reader.GetString(5) });
            }
        }

        return new RatingsTables(ratings, former, log, ledger, tombstones);
    }

    /// <summary>
    /// Empties the tables an envelope Replace replaces: every rating and its keys, the moderation log and
    /// the import ledger. The tombstones and the former members stay (a deleted rating never comes back through an import),
    /// and so does Meta, and so do the envelope ledger's rows that point at a deleted rating (they
    /// are how the next import of the same file finds that the rating was deleted here). <c>secure_delete</c> zeroes
    /// what goes.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <returns>The ratings deleted and the items they were on.</returns>
    public static (int Ratings, List<Guid> ItemIds) WipeForReplace(SqliteConnection connection, SqliteTransaction transaction)
    {
        var items = new List<Guid>();
        using (var command = Command(connection, transaction, "SELECT DISTINCT ItemId FROM Ratings;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                items.Add(Guid.Parse(reader.GetString(0)));
            }
        }

        using (var keys = Command(connection, transaction, "DELETE FROM RatingKeys;"))
        {
            keys.ExecuteNonQuery();
        }

        int ratings;
        using (var command = Command(connection, transaction, "DELETE FROM Ratings;"))
        {
            ratings = command.ExecuteNonQuery();
        }

        using (var command = Command(
            connection,
            transaction,
            "DELETE FROM ModerationLog; "
            + "DELETE FROM ImportLedgerRows WHERE RatingId NOT IN (SELECT RatingId FROM Tombstones); "
            + "DELETE FROM ImportLedger WHERE NOT EXISTS (SELECT 1 FROM ImportLedgerRows r WHERE r.Source = ImportLedger.Source AND r.SourceKey = ImportLedger.SourceKey);"))
        {
            command.ExecuteNonQuery();
        }

        return (ratings, items);
    }

    /// <summary>Counts the stored rows.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <returns>The counts.</returns>
    public static RatingsStoreCounts Count(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        long Scalar(string sql)
        {
            using var command = Command(connection, transaction, sql);
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new RatingsStoreCounts(
            Scalar("SELECT COUNT(*) FROM Ratings WHERE DetachedUtc IS NULL;"),
            Scalar("SELECT COUNT(*) FROM Ratings WHERE DetachedUtc IS NOT NULL;"),
            Scalar("SELECT COUNT(*) FROM Ratings WHERE DetachedUtc IS NULL AND ReviewText IS NOT NULL;"),
            Scalar("SELECT COUNT(DISTINCT UserId) FROM Ratings WHERE DetachedUtc IS NULL;"),
            Scalar("SELECT COUNT(*) FROM Tombstones;"),
            Scalar("SELECT COUNT(*) FROM ModerationLog;"),
            Scalar("SELECT COUNT(*) FROM ImportLedger;"));
    }
}
