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
/// The statements of the Ratings table and its keys: members' writes, deletes, and the reads by item, user and key.
/// </summary>
internal static partial class RatingsSql
{
    /// <summary>
    /// Writes one rating and replaces its keys.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="record">The validated rating.</param>
    /// <exception cref="PluginException">409: the member already has another attached rating of the item.</exception>
    /// <exception cref="InvalidOperationException">The database refused the row for another reason (a CHECK, NOT NULL or
    /// foreign key): a rule the store's validation doesn't check, so a fault, never the member's 409.</exception>
    public static void Upsert(SqliteConnection connection, SqliteTransaction transaction, RatingRecord record)
    {
        var id = Id(record.Id);
        var identity = record.Identity;
        try
        {
            using (var command = Command(connection, transaction, UpsertSql))
            {
                command.Parameters.AddWithValue("$Id", id);
                command.Parameters.AddWithValue("$UserId", Id(record.UserId));
                command.Parameters.AddWithValue("$ItemId", Id(identity.ItemId));
                command.Parameters.AddWithValue("$Stars2", (object?)record.Stars2 ?? DBNull.Value);
                command.Parameters.AddWithValue("$ReviewText", (object?)record.ReviewText ?? DBNull.Value);
                command.Parameters.AddWithValue("$IsSpoiler", record.IsSpoiler ? 1 : 0);
                command.Parameters.AddWithValue("$CreatedUtc", Time(record.CreatedUtc));
                command.Parameters.AddWithValue("$UpdatedUtc", Time(record.UpdatedUtc));
                command.Parameters.AddWithValue("$ReviewUpdatedUtc", Time(record.ReviewUpdatedUtc));
                command.Parameters.AddWithValue("$EditCount", record.EditCount);
                command.Parameters.AddWithValue("$Origin", record.Origin);
                AddIdentity(command, identity);
                command.Parameters.AddWithValue("$DetachedUtc", Time(record.DetachedUtc));
                command.Parameters.AddWithValue("$DetachReason", (object?)record.DetachReason ?? DBNull.Value);
                command.Parameters.AddWithValue("$MirroredValue", (object?)record.MirroredValue ?? DBNull.Value);
                command.Parameters.AddWithValue("$AttachedUtc", Time(record.AttachedUtc));
                command.ExecuteNonQuery();
            }
        }
        catch (SqliteException ex) when (IsUserItemConflict(ex))
        {
            throw new PluginException(PluginErrorKind.Conflict, "This member already has a rating of this item.", ex);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraint)
        {
            throw Refused(record.Id, ex);
        }

        WriteKeys(connection, transaction, record.Id, identity);
    }

    /// <summary>
    /// Sets a member's stars on an item: a keyed upsert (<see cref="SaveStarsSql"/>), then the row's keys.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="userId">The member.</param>
    /// <param name="identity">The item's identity, as captured now.</param>
    /// <param name="stars2">The stars in half-star units, 1 to 10.</param>
    /// <param name="utc">The time of the write.</param>
    /// <param name="warnings">Where a stored value read tolerantly is reported.</param>
    /// <returns>The row as stored.</returns>
    public static RatingRecord SaveStars(SqliteConnection connection, SqliteTransaction transaction, Guid userId, IdentitySnapshot identity, int stars2, DateTime utc, RatingsRowWarnings? warnings)
        => SaveForMember(connection, transaction, SaveStarsSql, userId, identity, stars2, null, false, utc, warnings);

    /// <summary>
    /// Sets a member's review on an item: a keyed upsert (<see cref="SaveReviewSql"/>, <c>EditCount</c> counted in it),
    /// then the row's keys.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="userId">The member.</param>
    /// <param name="identity">The item's identity, as captured now.</param>
    /// <param name="text">The normalised review.</param>
    /// <param name="isSpoiler">Whether it is marked as containing spoilers.</param>
    /// <param name="utc">The time of the write.</param>
    /// <param name="warnings">Where a stored value read tolerantly is reported.</param>
    /// <returns>The row as stored.</returns>
    public static RatingRecord SaveReview(SqliteConnection connection, SqliteTransaction transaction, Guid userId, IdentitySnapshot identity, string text, bool isSpoiler, DateTime utc, RatingsRowWarnings? warnings)
        => SaveForMember(connection, transaction, SaveReviewSql, userId, identity, null, text, isSpoiler, utc, warnings);

    /// <summary>
    /// Removes a row's stars; the row must keep its review.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="ratingId">The rating.</param>
    /// <param name="utc">The time of the write.</param>
    /// <param name="warnings">Where a stored value read tolerantly is reported.</param>
    /// <returns>The row as stored, or <c>null</c> when there is no such row with a review.</returns>
    public static RatingRecord? ClearStars(SqliteConnection connection, SqliteTransaction transaction, Guid ratingId, DateTime utc, RatingsRowWarnings? warnings)
        => UpdateReturning(connection, transaction, ClearStarsSql, ratingId, utc, warnings);

    /// <summary>
    /// Removes a row's review (also a moderator's "Remove text only"); the row must keep its stars.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="ratingId">The rating.</param>
    /// <param name="utc">The time of the write.</param>
    /// <param name="warnings">Where a stored value read tolerantly is reported.</param>
    /// <returns>The row as stored, or <c>null</c> when there is no such row with stars.</returns>
    public static RatingRecord? ClearReview(SqliteConnection connection, SqliteTransaction transaction, Guid ratingId, DateTime utc, RatingsRowWarnings? warnings)
        => UpdateReturning(connection, transaction, ClearReviewSql, ratingId, utc, warnings);

    /// <summary>
    /// Gets the item a rating is on, attached or detached.
    /// </summary>
    /// <param name="connection">A connection.</param>
    /// <param name="transaction">Its transaction, or <c>null</c>.</param>
    /// <param name="ratingId">The rating.</param>
    /// <returns>The item id, or <c>null</c> when there is no such rating.</returns>
    public static Guid? ItemIdOf(SqliteConnection connection, SqliteTransaction? transaction, Guid ratingId)
    {
        using var command = Command(connection, transaction, "SELECT ItemId FROM Ratings WHERE Id = $Id;");
        command.Parameters.AddWithValue("$Id", Id(ratingId));
        return command.ExecuteScalar() is string id ? Guid.Parse(id) : null;
    }

    /// <summary>
    /// Deletes a rating (its keys cascade) and writes its tombstone.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="ratingId">The rating.</param>
    /// <param name="deletedBy">Who deleted it.</param>
    /// <param name="deletedUtc">When.</param>
    /// <returns>Whether it existed.</returns>
    public static bool Delete(SqliteConnection connection, SqliteTransaction transaction, Guid ratingId, string deletedBy, DateTime deletedUtc)
        => DeleteRow(connection, transaction, ratingId, deletedBy, deletedUtc) is not null;

    /// <summary>
    /// Deletes a rating (its keys cascade) and writes its tombstone, as <see cref="Delete"/> does.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="ratingId">The rating.</param>
    /// <param name="deletedBy">Who deleted it.</param>
    /// <param name="deletedUtc">When.</param>
    /// <param name="origin">Where (<see cref="RatingValues.DeletionOrigin"/>); null for this server.</param>
    /// <returns>The item it was on, or <c>null</c> when there was no such rating.</returns>
    public static Guid? DeleteRow(SqliteConnection connection, SqliteTransaction transaction, Guid ratingId, string deletedBy, DateTime deletedUtc, string? origin = null)
    {
        string? userId = null;
        string? itemId = null;
        using (var find = Command(connection, transaction, "SELECT UserId, ItemId FROM Ratings WHERE Id = $Id;"))
        {
            find.Parameters.AddWithValue("$Id", Id(ratingId));
            using var reader = find.ExecuteReader();
            if (reader.Read())
            {
                userId = reader.GetString(0);
                itemId = reader.GetString(1);
            }
        }

        if (userId is null)
        {
            return null;
        }

        using (var delete = Command(connection, transaction, "DELETE FROM Ratings WHERE Id = $Id;"))
        {
            delete.Parameters.AddWithValue("$Id", Id(ratingId));
            delete.ExecuteNonQuery();
        }

        using var tombstone = Command(
            connection,
            transaction,
            "INSERT OR REPLACE INTO Tombstones (RatingId, UserId, ItemId, DeletedUtc, DeletedBy, Origin) VALUES ($Id, $UserId, $ItemId, $DeletedUtc, $DeletedBy, $Origin);");
        tombstone.Parameters.AddWithValue("$Id", Id(ratingId));
        tombstone.Parameters.AddWithValue("$UserId", userId);
        tombstone.Parameters.AddWithValue("$ItemId", itemId!);
        tombstone.Parameters.AddWithValue("$DeletedUtc", Time(deletedUtc));
        tombstone.Parameters.AddWithValue("$DeletedBy", deletedBy);
        tombstone.Parameters.AddWithValue("$Origin", origin ?? RatingValues.DeletionOrigin.Local);
        tombstone.ExecuteNonQuery();
        return Guid.Parse(itemId!);
    }

    /// <summary>
    /// Removes a detached rating (its keys cascade) without a tombstone: the kit's archive holds it now.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="ratingId">The rating.</param>
    /// <returns>The item it was on, or <c>null</c> when there was no such detached rating.</returns>
    public static Guid? RemoveDetachedRow(SqliteConnection connection, SqliteTransaction transaction, Guid ratingId)
    {
        using var delete = Command(connection, transaction, "DELETE FROM Ratings WHERE Id = $Id AND DetachedUtc IS NOT NULL RETURNING ItemId;");
        delete.Parameters.AddWithValue("$Id", Id(ratingId));
        return delete.ExecuteScalar() is string itemId ? Guid.Parse(itemId) : null;
    }

    /// <summary>Reads ratings by a condition.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="transaction">The transaction the read is part of (a writer's), or <c>null</c>.</param>
    /// <param name="warnings">Where a stored value read tolerantly is reported.</param>
    /// <param name="where">The condition (and order), with <c>$</c> parameters.</param>
    /// <param name="parameters">The parameters' values.</param>
    /// <returns>The ratings.</returns>
    public static List<RatingRecord> Ratings(SqliteConnection connection, SqliteTransaction? transaction, RatingsRowWarnings? warnings, string where, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, transaction, "SELECT " + Columns + " FROM Ratings " + where);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = new List<RatingRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(ReadRating(reader, warnings));
        }

        return result;
    }

    /// <summary>Reads the summary rows of items, in chunks.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="itemIds">The items.</param>
    /// <returns>The rows.</returns>
    public static List<SummaryRow> SummaryRows(SqliteConnection connection, IReadOnlyCollection<Guid> itemIds)
    {
        var result = new List<SummaryRow>();
        foreach (var chunk in itemIds.Distinct().Chunk(InChunk))
        {
            using var command = Command(connection, null, "SELECT ItemId, UserId, Stars2, (ReviewText IS NOT NULL) FROM Ratings WHERE DetachedUtc IS NULL AND ItemId IN (" + Placeholders(chunk.Length) + ");");
            AddList(command, chunk.Select(Id));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new SummaryRow(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetInt64(3) != 0));
            }
        }

        return result;
    }

    /// <summary>Reads a rating's keys.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="ratingId">The rating.</param>
    /// <returns>The keys.</returns>
    public static List<string> Keys(SqliteConnection connection, Guid ratingId)
    {
        using var command = Command(connection, null, "SELECT Key FROM RatingKeys WHERE RatingId = $Id ORDER BY Key;");
        command.Parameters.AddWithValue("$Id", Id(ratingId));
        var result = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    /// <summary>Reads the ratings sharing any of the keys.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="warnings">Where a stored value read tolerantly is reported.</param>
    /// <param name="keys">The keys.</param>
    /// <param name="detached">Detached (true) or attached (false) ratings.</param>
    /// <returns>The ratings, each once.</returns>
    public static List<RatingRecord> ByKeys(SqliteConnection connection, RatingsRowWarnings? warnings, IReadOnlyCollection<string> keys, bool detached)
    {
        var seen = new HashSet<Guid>();
        var result = new List<RatingRecord>();
        foreach (var chunk in keys.Distinct(StringComparer.Ordinal).Chunk(InChunk))
        {
            using var command = Command(
                connection,
                null,
                "SELECT " + Columns + " FROM Ratings WHERE Id IN (SELECT RatingId FROM RatingKeys WHERE Key IN (" + Placeholders(chunk.Length) + ")) AND "
                + (detached ? "DetachedUtc IS NOT NULL" : "DetachedUtc IS NULL") + " ORDER BY Id;");
            AddList(command, chunk);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var record = ReadRating(reader, warnings);
                if (seen.Add(record.Id))
                {
                    result.Add(record);
                }
            }
        }

        return result;
    }

    /// <summary>Reads the ids of the items whose attached ratings share any of the keys: ids only, never a row's text.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="keys">The keys.</param>
    /// <returns>The item ids, each once, in id order.</returns>
    public static List<Guid> AttachedItemIdsByKeys(SqliteConnection connection, IReadOnlyCollection<string> keys)
    {
        var result = new SortedSet<Guid>();
        foreach (var chunk in keys.Distinct(StringComparer.Ordinal).Chunk(InChunk))
        {
            using var command = Command(
                connection,
                null,
                "SELECT DISTINCT ItemId FROM Ratings WHERE Id IN (SELECT RatingId FROM RatingKeys WHERE Key IN (" + Placeholders(chunk.Length) + ")) AND DetachedUtc IS NULL;");
            AddList(command, chunk);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                result.Add(Guid.Parse(reader.GetString(0)));
            }
        }

        return [.. result];
    }

    /// <summary>
    /// Reads the ratings on items or inside them: the rows whose <c>ItemId</c>, <c>SeriesId</c>,
    /// <c>SeasonId</c> or <c>AlbumId</c> is one of the ids (the indexes <c>IX_Ratings_Item</c>, <c>_Series</c>,
    /// <c>_Season</c>, <c>_Album</c>), so a removed series or album names the rows of its episodes or tracks too.
    /// </summary>
    /// <param name="connection">A connection.</param>
    /// <param name="transaction">The unit of work's transaction, or null for a reader's.</param>
    /// <param name="warnings">Where a stored value read tolerantly is reported.</param>
    /// <param name="itemIds">The item ids.</param>
    /// <param name="includeDetached">Whether detached rows count too (the move journal moves them).</param>
    /// <returns>The ratings, each once, in id order per chunk.</returns>
    public static List<RatingRecord> On(SqliteConnection connection, SqliteTransaction? transaction, RatingsRowWarnings? warnings, IReadOnlyCollection<Guid> itemIds, bool includeDetached)
    {
        var seen = new HashSet<Guid>();
        var result = new List<RatingRecord>();
        foreach (var chunk in itemIds.Where(id => id != Guid.Empty).Distinct().Select(Id).Chunk(InChunk))
        {
            var list = Placeholders(chunk.Length);
            using var command = Command(
                connection,
                transaction,
                "SELECT " + Columns + " FROM Ratings WHERE (ItemId IN (" + list + ") OR SeriesId IN (" + list + ") OR SeasonId IN (" + list
                + ") OR AlbumId IN (" + list + "))" + (includeDetached ? string.Empty : " AND DetachedUtc IS NULL") + " ORDER BY Id;");
            AddList(command, chunk);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var record = ReadRating(reader, warnings);
                if (seen.Add(record.Id))
                {
                    result.Add(record);
                }
            }
        }

        return result;
    }

    /// <summary>Reads the ids of the items with attached ratings, each once (the verify sweep's list).</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <returns>The item ids, in id order.</returns>
    public static List<Guid> AttachedItemIds(SqliteConnection connection)
    {
        using var command = Command(connection, null, "SELECT DISTINCT ItemId FROM Ratings WHERE DetachedUtc IS NULL ORDER BY ItemId;");
        var result = new List<Guid>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(Guid.Parse(reader.GetString(0)));
        }

        return result;
    }

    /// <summary>Counts the attached ratings and reviews by their item's kind.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <returns>The ratings and reviews of each stored kind name.</returns>
    public static IReadOnlyDictionary<string, (int Ratings, int Reviews)> CountAttachedByKind(SqliteConnection connection)
    {
        using var command = Command(connection, null, "SELECT ItemKind, COUNT(*), COUNT(ReviewText) FROM Ratings WHERE DetachedUtc IS NULL GROUP BY ItemKind;");
        var result = new Dictionary<string, (int Ratings, int Reviews)>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result[reader.GetString(0)] = (reader.GetInt32(1), reader.GetInt32(2));
        }

        return result;
    }

    /// <summary>Counts the attached reviews longer than a limit in UTF-16 code units, as <c>ReviewText.Validate</c> measures
    /// them.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="length">The limit.</param>
    /// <returns>The count.</returns>
    public static int CountReviewsLongerThan(SqliteConnection connection, int length)
    {
        // SQLite's length() counts code points, and a text's UTF-16 length is from that to twice that: only the texts of
        // more than half the limit are read, and measured here.
        using var command = Command(connection, null, "SELECT ReviewText FROM Ratings WHERE DetachedUtc IS NULL AND ReviewText IS NOT NULL AND length(ReviewText) * 2 > $Length;");
        command.Parameters.AddWithValue("$Length", length);
        var count = 0;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(0).Length > length)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Counts the ratings of every user id, attached and detached ones, leaving out the former members' (the
    /// reconciliation excludes <c>FormerUsers</c>). One pass over <c>IX_Ratings_User</c>.
    /// </summary>
    /// <param name="connection">A reader's connection.</param>
    /// <returns>User id → ratings.</returns>
    public static Dictionary<Guid, int> CountByUser(SqliteConnection connection)
    {
        using var command = Command(connection, null, "SELECT UserId, COUNT(*) FROM Ratings WHERE UserId NOT IN (SELECT Id FROM FormerUsers) GROUP BY UserId;");
        var result = new Dictionary<Guid, int>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (Guid.TryParse(reader.GetString(0), out var id) && id != Guid.Empty)
            {
                result[id] = reader.GetInt32(1);
            }
        }

        return result;
    }

    private static RatingRecord SaveForMember(SqliteConnection connection, SqliteTransaction transaction, string sql, Guid userId, IdentitySnapshot identity, int? stars2, string? text, bool isSpoiler, DateTime utc, RatingsRowWarnings? warnings)
    {
        var newId = Guid.NewGuid();
        RatingRecord row;
        try
        {
            using var command = Command(connection, transaction, sql);
            command.Parameters.AddWithValue("$Id", Id(newId));
            command.Parameters.AddWithValue("$UserId", Id(userId));
            command.Parameters.AddWithValue("$ItemId", Id(identity.ItemId));
            command.Parameters.AddWithValue("$Stars2", (object?)stars2 ?? DBNull.Value);
            command.Parameters.AddWithValue("$ReviewText", (object?)text ?? DBNull.Value);
            command.Parameters.AddWithValue("$IsSpoiler", isSpoiler && text is not null ? 1 : 0);
            command.Parameters.AddWithValue("$Now", Time(utc));
            command.Parameters.AddWithValue("$ReviewUpdatedUtc", text is null ? DBNull.Value : Time(utc));
            AddIdentity(command, identity);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new InvalidOperationException("The database returned no row for a member's write.");
            }

            row = ReadRating(reader, warnings);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraint)
        {
            throw Refused(newId, ex);
        }

        WriteKeys(connection, transaction, row.Id, identity);
        return row;
    }

    private static RatingRecord? UpdateReturning(SqliteConnection connection, SqliteTransaction transaction, string sql, Guid ratingId, DateTime utc, RatingsRowWarnings? warnings)
    {
        try
        {
            using var command = Command(connection, transaction, sql);
            command.Parameters.AddWithValue("$Id", Id(ratingId));
            command.Parameters.AddWithValue("$Now", Time(utc));
            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadRating(reader, warnings) : null;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraint)
        {
            throw Refused(ratingId, ex);
        }
    }

    // The identity snapshot's columns; the kit snapshot's RunTimeTicks and Extra have none.
    private static void AddIdentity(SqliteCommand command, IdentitySnapshot identity)
    {
        command.Parameters.AddWithValue("$ItemKind", identity.Kind);
        command.Parameters.AddWithValue("$ItemName", string.IsNullOrEmpty(identity.Name) ? DBNull.Value : identity.Name);
        command.Parameters.AddWithValue("$ProductionYear", (object?)identity.Year ?? DBNull.Value);
        command.Parameters.AddWithValue("$ProviderIds", (object?)ProviderIdsJson.Write(identity.ProviderIds) ?? DBNull.Value);
        command.Parameters.AddWithValue("$SeriesProviderIds", (object?)ProviderIdsJson.Write(identity.SeriesProviderIds) ?? DBNull.Value);
        command.Parameters.AddWithValue("$SeriesName", (object?)identity.SeriesName ?? DBNull.Value);
        command.Parameters.AddWithValue("$SeasonNumber", (object?)identity.Season ?? DBNull.Value);
        command.Parameters.AddWithValue("$EpisodeNumber", (object?)identity.Episode ?? DBNull.Value);
        command.Parameters.AddWithValue("$ItemPath", (object?)identity.Path ?? DBNull.Value);
        command.Parameters.AddWithValue("$SeriesId", Id(identity.SeriesId));
        command.Parameters.AddWithValue("$SeasonId", Id(identity.SeasonId));
        command.Parameters.AddWithValue("$AlbumId", Id(identity.AlbumId));
    }

    // A rating's keys, replaced: the kit's ItemIdentity.StrongKeys of its identity (RatingKeys).
    private static void WriteKeys(SqliteConnection connection, SqliteTransaction transaction, Guid ratingId, IdentitySnapshot identity)
    {
        var id = Id(ratingId);
        using (var delete = Command(connection, transaction, "DELETE FROM RatingKeys WHERE RatingId = $Id;"))
        {
            delete.Parameters.AddWithValue("$Id", id);
            delete.ExecuteNonQuery();
        }

        using var insert = Command(connection, transaction, "INSERT OR IGNORE INTO RatingKeys (RatingId, Key) VALUES ($Id, $Key);");
        var key = insert.Parameters.Add("$Key", SqliteType.Text);
        insert.Parameters.AddWithValue("$Id", id);
        foreach (var value in ItemIdentity.StrongKeys(identity))
        {
            key.Value = value;
            insert.ExecuteNonQuery();
        }
    }

    // UX_Ratings_User_Item, the one constraint a member's write can meet (a second attached rating of the same item): SQLite
    // names a unique index on plain columns by its columns.
    private static bool IsUserItemConflict(SqliteException ex)
        => ex.SqliteExtendedErrorCode == SqliteConstraintUnique && ex.Message.Contains(UserItemColumns, StringComparison.Ordinal);

    // Any other constraint: the store's validation and the schema disagree. A fault (500), never the member's 409; the
    // message names the constraint and the row's id, never a value.
    private static InvalidOperationException Refused(Guid ratingId, SqliteException ex)
        => new(string.Create(CultureInfo.InvariantCulture, $"The database refused the rating {ratingId:N} although it passed the store's validation: {ex.Message} (SQLite error {ex.SqliteErrorCode}/{ex.SqliteExtendedErrorCode})."), ex);
}
