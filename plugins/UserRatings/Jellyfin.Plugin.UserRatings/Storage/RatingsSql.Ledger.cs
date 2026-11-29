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
/// The statements of the tombstones, the import ledger, Meta and the former members.
/// </summary>
internal static partial class RatingsSql
{
    /// <summary>
    /// Writes the tombstone of a rating the live table doesn't hold (an archived one).
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="ratingId">The rating.</param>
    /// <param name="userId">Its member.</param>
    /// <param name="itemId">The item it was on.</param>
    /// <param name="deletedBy">Who deleted it.</param>
    /// <param name="deletedUtc">When.</param>
    /// <param name="origin">Where (<see cref="RatingValues.DeletionOrigin"/>); null for this server.</param>
    public static void AddTombstone(SqliteConnection connection, SqliteTransaction transaction, Guid ratingId, Guid userId, Guid itemId, string deletedBy, DateTime deletedUtc, string? origin = null)
    {
        using var tombstone = Command(
            connection,
            transaction,
            "INSERT OR REPLACE INTO Tombstones (RatingId, UserId, ItemId, DeletedUtc, DeletedBy, Origin) VALUES ($Id, $UserId, $ItemId, $DeletedUtc, $DeletedBy, $Origin);");
        tombstone.Parameters.AddWithValue("$Id", Id(ratingId));
        tombstone.Parameters.AddWithValue("$UserId", Id(userId));
        tombstone.Parameters.AddWithValue("$ItemId", Id(itemId));
        tombstone.Parameters.AddWithValue("$DeletedUtc", Time(deletedUtc));
        tombstone.Parameters.AddWithValue("$DeletedBy", deletedBy);
        tombstone.Parameters.AddWithValue("$Origin", origin ?? RatingValues.DeletionOrigin.Local);
        tombstone.ExecuteNonQuery();
    }

    /// <summary>
    /// Whether a rating id has a tombstone.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">Its transaction, if any.</param>
    /// <param name="ratingId">The rating.</param>
    /// <returns>Whether it has one.</returns>
    public static bool HasTombstone(SqliteConnection connection, SqliteTransaction? transaction, Guid ratingId)
    {
        using var command = Command(connection, transaction, "SELECT EXISTS (SELECT 1 FROM Tombstones WHERE RatingId = $Id);");
        command.Parameters.AddWithValue("$Id", Id(ratingId));
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>
    /// Records an imported source entry and replaces its rows.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="entry">The entry.</param>
    public static void RecordImport(SqliteConnection connection, SqliteTransaction transaction, ImportLedgerRecord entry)
    {
        using (var ledger = Command(
            connection,
            transaction,
            "INSERT OR REPLACE INTO ImportLedger (Source, SourceKey, SourceUpdatedUtc, ImportedUtc) VALUES ($Source, $SourceKey, $SourceUpdatedUtc, $ImportedUtc); "
            + "DELETE FROM ImportLedgerRows WHERE Source = $Source AND SourceKey = $SourceKey;"))
        {
            ledger.Parameters.AddWithValue("$Source", entry.Source);
            ledger.Parameters.AddWithValue("$SourceKey", entry.SourceKey);
            ledger.Parameters.AddWithValue("$SourceUpdatedUtc", Time(entry.SourceUpdatedUtc));
            ledger.Parameters.AddWithValue("$ImportedUtc", Time(entry.ImportedUtc));
            ledger.ExecuteNonQuery();
        }

        using var rows = Command(connection, transaction, "INSERT OR IGNORE INTO ImportLedgerRows (Source, SourceKey, RatingId) VALUES ($Source, $SourceKey, $RatingId);");
        rows.Parameters.AddWithValue("$Source", entry.Source);
        rows.Parameters.AddWithValue("$SourceKey", entry.SourceKey);
        var rating = rows.Parameters.Add("$RatingId", SqliteType.Text);
        foreach (var id in entry.RatingIds.Distinct())
        {
            rating.Value = Id(id);
            rows.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Sets a meta value.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="key">The key.</param>
    /// <param name="value">The value.</param>
    public static void SetMeta(SqliteConnection connection, SqliteTransaction transaction, string key, string value)
    {
        using var command = Command(connection, transaction, "INSERT INTO Meta (Key, Value) VALUES ($Key, $Value) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;");
        command.Parameters.AddWithValue("$Key", key);
        command.Parameters.AddWithValue("$Value", value);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Adds a former member (the <c>Anonymize</c> policy).
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="id">The id the user's rows carry from now on.</param>
    /// <param name="originalUserId">The deleted user's id.</param>
    /// <param name="displayName">The name shown ("Former member", "Former member 2", …).</param>
    /// <param name="deletedUtc">When the user was deleted.</param>
    public static void AddFormerUser(SqliteConnection connection, SqliteTransaction transaction, Guid id, Guid originalUserId, string displayName, DateTime deletedUtc)
    {
        using var command = Command(connection, transaction, "INSERT INTO FormerUsers (Id, OriginalUserId, DisplayName, DeletedUtc) VALUES ($Id, $OriginalUserId, $DisplayName, $DeletedUtc);");
        command.Parameters.AddWithValue("$Id", Id(id));
        command.Parameters.AddWithValue("$OriginalUserId", Id(originalUserId));
        command.Parameters.AddWithValue("$DisplayName", displayName);
        command.Parameters.AddWithValue("$DeletedUtc", Time(deletedUtc));
        command.ExecuteNonQuery();
    }

    /// <summary>Reads a tombstone.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="ratingId">The rating's id.</param>
    /// <returns>The tombstone, or null.</returns>
    public static TombstoneRecord? Tombstone(SqliteConnection connection, Guid ratingId) => Tombstone(connection, null, ratingId);

    /// <summary>Reads a user's tombstones on an item, oldest first (the JE import's guard).</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">Its transaction, if any.</param>
    /// <param name="userId">The user.</param>
    /// <param name="itemId">The item.</param>
    /// <returns>The tombstones.</returns>
    public static IReadOnlyList<TombstoneRecord> TombstonesOf(SqliteConnection connection, SqliteTransaction? transaction, Guid userId, Guid itemId)
    {
        using var command = Command(connection, transaction, "SELECT RatingId, UserId, ItemId, DeletedUtc, DeletedBy, Origin FROM Tombstones WHERE UserId = $User AND ItemId = $Item ORDER BY DeletedUtc, RatingId;");
        command.Parameters.AddWithValue("$User", Id(userId));
        command.Parameters.AddWithValue("$Item", Id(itemId));
        using var reader = command.ExecuteReader();
        var found = new List<TombstoneRecord>();
        while (reader.Read())
        {
            found.Add(new TombstoneRecord(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)), ParseTime(reader.GetString(3)), reader.GetString(4)) { Origin = reader.GetString(5) });
        }

        return found;
    }

    /// <summary>Reads a tombstone, inside a transaction (the writer's).</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">Its transaction, if any.</param>
    /// <param name="ratingId">The rating's id.</param>
    /// <returns>The tombstone, or null.</returns>
    public static TombstoneRecord? Tombstone(SqliteConnection connection, SqliteTransaction? transaction, Guid ratingId)
    {
        using var command = Command(connection, transaction, "SELECT RatingId, UserId, ItemId, DeletedUtc, DeletedBy, Origin FROM Tombstones WHERE RatingId = $Id;");
        command.Parameters.AddWithValue("$Id", Id(ratingId));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new TombstoneRecord(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)), ParseTime(reader.GetString(3)), reader.GetString(4)) { Origin = reader.GetString(5) }
            : null;
    }

    /// <summary>Reads an imported source entry with its rows.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="source">The source.</param>
    /// <param name="sourceKey">The entry's key.</param>
    /// <param name="transaction">The unit of work's transaction, or null for a reader's (the import reads it in its write).</param>
    /// <returns>The entry, or null.</returns>
    public static ImportLedgerRecord? Import(SqliteConnection connection, string source, string sourceKey, SqliteTransaction? transaction = null)
    {
        DateTime updated;
        DateTime imported;
        using (var command = Command(connection, transaction, "SELECT SourceUpdatedUtc, ImportedUtc FROM ImportLedger WHERE Source = $Source AND SourceKey = $SourceKey;"))
        {
            command.Parameters.AddWithValue("$Source", source);
            command.Parameters.AddWithValue("$SourceKey", sourceKey);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            updated = ParseTime(reader.GetString(0));
            imported = ParseTime(reader.GetString(1));
        }

        using var rows = Command(connection, transaction, "SELECT RatingId FROM ImportLedgerRows WHERE Source = $Source AND SourceKey = $SourceKey ORDER BY RatingId;");
        rows.Parameters.AddWithValue("$Source", source);
        rows.Parameters.AddWithValue("$SourceKey", sourceKey);
        var ids = new List<Guid>();
        using (var reader = rows.ExecuteReader())
        {
            while (reader.Read())
            {
                ids.Add(Guid.Parse(reader.GetString(0)));
            }
        }

        return new ImportLedgerRecord(source, sourceKey, updated, imported, ids);
    }

    /// <summary>Reads a meta value.</summary>
    /// <param name="connection">A connection.</param>
    /// <param name="key">The key.</param>
    /// <param name="transaction">The unit of work's transaction, or null for a reader's.</param>
    /// <returns>The value, or null.</returns>
    public static string? Meta(SqliteConnection connection, string key, SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, transaction, "SELECT Value FROM Meta WHERE Key = $Key;");
        command.Parameters.AddWithValue("$Key", key);
        return command.ExecuteScalar() as string;
    }

    /// <summary>Reads the former members (the <c>Anonymize</c> policy): the ids their rows carry now, with the names shown.</summary>
    /// <param name="connection">A connection.</param>
    /// <param name="transaction">The unit of work's transaction, or null for a reader's.</param>
    /// <returns>Id → display name.</returns>
    public static Dictionary<Guid, string> FormerUsers(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, transaction, "SELECT Id, DisplayName FROM FormerUsers;");
        var result = new Dictionary<Guid, string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result[Guid.Parse(reader.GetString(0))] = reader.GetString(1);
        }

        return result;
    }

    /// <summary>Adds a former member's row unless one with its id is there (the envelope import).</summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="row">The row.</param>
    /// <returns>Whether it was added.</returns>
    public static bool AddFormerUserIfAbsent(SqliteConnection connection, SqliteTransaction transaction, FormerUserRecord row)
    {
        ArgumentNullException.ThrowIfNull(row);
        using var command = Command(connection, transaction, "INSERT OR IGNORE INTO FormerUsers (Id, OriginalUserId, DisplayName, DeletedUtc, Origin) VALUES ($Id, $OriginalUserId, $DisplayName, $DeletedUtc, $Origin);");
        command.Parameters.AddWithValue("$Id", Id(row.Id));
        command.Parameters.AddWithValue("$OriginalUserId", Id(row.OriginalUserId));
        command.Parameters.AddWithValue("$DisplayName", row.DisplayName);
        command.Parameters.AddWithValue("$DeletedUtc", Time(row.DeletedUtc));
        command.Parameters.AddWithValue("$Origin", string.IsNullOrWhiteSpace(row.Origin) ? RatingValues.DeletionOrigin.Local : row.Origin);
        return command.ExecuteNonQuery() > 0;
    }
}
