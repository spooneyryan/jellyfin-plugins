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
/// The SQL of <see cref="SqliteRatingsStore"/>: every member takes a connection (and a transaction for writes), so every
/// SQLite type of the plugin's own code is in this class's signatures and in the store's <c>NoInlining</c> methods that
/// call it (the kit's isolation; the tests check it on the compiled IL). Ids are stored as <c>"N"</c> GUIDs, times as
/// ISO-8601 round-trip UTC text, provider-id maps as JSON.
/// </summary>
internal static partial class RatingsSql
{
    /// <summary>How many values one <c>IN (…)</c> carries.</summary>
    public const int InChunk = 500;

    private const int SqliteConstraint = 19;

    // SQLITE_CONSTRAINT_UNIQUE, and the columns SQLite names for UX_Ratings_User_Item.
    private const int SqliteConstraintUnique = 2067;
    private const string UserItemColumns = "Ratings.UserId, Ratings.ItemId";

    private const string Columns =
        "Id, UserId, ItemId, Stars2, ReviewText, IsSpoiler, CreatedUtc, UpdatedUtc, ReviewUpdatedUtc, EditCount, Origin, "
        + "ItemKind, ItemName, ProductionYear, ProviderIds, SeriesProviderIds, SeriesName, SeasonNumber, EpisodeNumber, ItemPath, "
        + "SeriesId, SeasonId, AlbumId, DetachedUtc, DetachReason, MirroredValue, AttachedUtc";

    private const string UpsertSql =
        "INSERT INTO Ratings (" + Columns + ") VALUES ($Id, $UserId, $ItemId, $Stars2, $ReviewText, $IsSpoiler, $CreatedUtc, $UpdatedUtc, "
        + "$ReviewUpdatedUtc, $EditCount, $Origin, $ItemKind, $ItemName, $ProductionYear, $ProviderIds, $SeriesProviderIds, $SeriesName, "
        + "$SeasonNumber, $EpisodeNumber, $ItemPath, $SeriesId, $SeasonId, $AlbumId, $DetachedUtc, $DetachReason, $MirroredValue, $AttachedUtc) "
        + "ON CONFLICT(Id) DO UPDATE SET UserId = excluded.UserId, ItemId = excluded.ItemId, Stars2 = excluded.Stars2, "
        + "ReviewText = excluded.ReviewText, IsSpoiler = excluded.IsSpoiler, CreatedUtc = excluded.CreatedUtc, UpdatedUtc = excluded.UpdatedUtc, "
        + "ReviewUpdatedUtc = excluded.ReviewUpdatedUtc, EditCount = excluded.EditCount, Origin = excluded.Origin, ItemKind = excluded.ItemKind, "
        + "ItemName = excluded.ItemName, ProductionYear = excluded.ProductionYear, ProviderIds = excluded.ProviderIds, "
        + "SeriesProviderIds = excluded.SeriesProviderIds, SeriesName = excluded.SeriesName, SeasonNumber = excluded.SeasonNumber, "
        + "EpisodeNumber = excluded.EpisodeNumber, ItemPath = excluded.ItemPath, SeriesId = excluded.SeriesId, SeasonId = excluded.SeasonId, "
        + "AlbumId = excluded.AlbumId, DetachedUtc = excluded.DetachedUtc, DetachReason = excluded.DetachReason, MirroredValue = excluded.MirroredValue, "
        + "AttachedUtc = excluded.AttachedUtc;";

    // A member's write, keyed by member and item: a new row, or on the attached row the member already
    // has (UX_Ratings_User_Item, a partial index, so the conflict target repeats its WHERE) only the columns this write
    // changes, plus the identity snapshot, refreshed on every write. A double click or two tabs is last-write-wins,
    // never a 409. RETURNING gives the row as stored (SQLite 3.35+; the server's is 3.46.1).
    private const string MemberInsert =
        "INSERT INTO Ratings (" + Columns + ") VALUES ($Id, $UserId, $ItemId, $Stars2, $ReviewText, $IsSpoiler, $Now, $Now, $ReviewUpdatedUtc, 0, 'User', "
        + "$ItemKind, $ItemName, $ProductionYear, $ProviderIds, $SeriesProviderIds, $SeriesName, $SeasonNumber, $EpisodeNumber, $ItemPath, "
        + "$SeriesId, $SeasonId, $AlbumId, NULL, NULL, NULL, NULL) "
        + "ON CONFLICT(UserId, ItemId) WHERE DetachedUtc IS NULL DO UPDATE SET ";

    private const string IdentitySet =
        "ItemKind = excluded.ItemKind, ItemName = excluded.ItemName, ProductionYear = excluded.ProductionYear, ProviderIds = excluded.ProviderIds, "
        + "SeriesProviderIds = excluded.SeriesProviderIds, SeriesName = excluded.SeriesName, SeasonNumber = excluded.SeasonNumber, "
        + "EpisodeNumber = excluded.EpisodeNumber, ItemPath = excluded.ItemPath, SeriesId = excluded.SeriesId, SeasonId = excluded.SeasonId, "
        + "AlbumId = excluded.AlbumId";

    private const string SaveStarsSql =
        MemberInsert + "Stars2 = excluded.Stars2, UpdatedUtc = excluded.UpdatedUtc, " + IdentitySet + " RETURNING " + Columns + ";";

    // EditCount counts changes of an existing text, the first text isn't one, so "(edited)" never comes from the
    // spoiler flag; ReviewUpdatedUtc moves when the text or the spoiler flag changes (the flag
    // is part of the review, so a window that read it before gets the 409 of IfReviewUpdatedUtc instead of putting the old
    // flag back with a 200). Every SET expression sees the row as it was.
    private const string SaveReviewSql =
        MemberInsert + "ReviewText = excluded.ReviewText, IsSpoiler = excluded.IsSpoiler, "
        + "EditCount = Ratings.EditCount + (Ratings.ReviewText IS NOT NULL AND Ratings.ReviewText IS NOT excluded.ReviewText), "
        + "ReviewUpdatedUtc = CASE WHEN Ratings.ReviewText IS excluded.ReviewText AND Ratings.IsSpoiler IS excluded.IsSpoiler THEN Ratings.ReviewUpdatedUtc ELSE excluded.ReviewUpdatedUtc END, "
        + "UpdatedUtc = excluded.UpdatedUtc, " + IdentitySet + " RETURNING " + Columns + ";";

    private const string ClearStarsSql =
        "UPDATE Ratings SET Stars2 = NULL, UpdatedUtc = $Now WHERE Id = $Id AND ReviewText IS NOT NULL RETURNING " + Columns + ";";

    // The review gone, the row is star-only: a later review starts again, not "(edited)".
    private const string ClearReviewSql =
        "UPDATE Ratings SET ReviewText = NULL, IsSpoiler = 0, ReviewUpdatedUtc = NULL, EditCount = 0, UpdatedUtc = $Now "
        + "WHERE Id = $Id AND Stars2 IS NOT NULL RETURNING " + Columns + ";";

    // ------------------------------------------------------------------------------------------------ values

    /// <summary>Formats an id as the database stores it.</summary>
    /// <param name="id">The id.</param>
    /// <returns>The <c>"N"</c> text.</returns>
    public static string Id(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Formats a time as the database stores it.</summary>
    /// <param name="utc">The time; a time of unspecified kind counts as UTC.</param>
    /// <returns>The ISO-8601 round-trip UTC text.</returns>
    public static string Time(DateTime utc)
        => KitTime.ToUtc(utc).ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Parses a stored time.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The UTC time.</returns>
    public static DateTime ParseTime(string text)
    {
        return KitTime.ToUtc(DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    private static object Id(Guid? id) => id is { } value ? Id(value) : DBNull.Value;

    private static object Time(DateTime? utc) => utc is { } value ? Time(value) : DBNull.Value;

    // A provider-id map, read tolerantly (ProviderIdsJson), one Warning per row and column.
    private static Dictionary<string, string>? ReadIds(SqliteDataReader reader, int column, Guid ratingId, string name, RatingsRowWarnings? warnings)
    {
        if (reader.IsDBNull(column))
        {
            return null;
        }

        var ids = ProviderIdsJson.Read(reader.GetString(column), out var problem);
        if (problem is not null)
        {
            warnings?.ProviderIds(ratingId, name, problem, ids.Count);
        }

        return ids;
    }

    private static Guid? ParseId(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : Guid.Parse(reader.GetString(column));

    private static int? Int(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetInt32(column);

    private static string? Text(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    private static RatingRecord ReadRating(SqliteDataReader reader, RatingsRowWarnings? warnings)
    {
        var id = Guid.Parse(reader.GetString(0));
        return new()
        {
            Id = id,
            UserId = Guid.Parse(reader.GetString(1)),
            Stars2 = Int(reader, 3),
            ReviewText = Text(reader, 4),
            IsSpoiler = reader.GetInt64(5) != 0,
            CreatedUtc = ParseTime(reader.GetString(6)),
            UpdatedUtc = ParseTime(reader.GetString(7)),
            ReviewUpdatedUtc = reader.IsDBNull(8) ? null : ParseTime(reader.GetString(8)),
            EditCount = reader.GetInt32(9),
            Origin = reader.GetString(10),
            Identity = new IdentitySnapshot
            {
                ItemId = Guid.Parse(reader.GetString(2)),
                Kind = reader.GetString(11),
                Name = Text(reader, 12) ?? string.Empty,
                Year = Int(reader, 13),
                ProviderIds = ReadIds(reader, 14, id, "ProviderIds", warnings) ?? new Dictionary<string, string>(),
                SeriesProviderIds = ReadIds(reader, 15, id, "SeriesProviderIds", warnings),
                SeriesName = Text(reader, 16),
                Season = Int(reader, 17),
                Episode = Int(reader, 18),
                Path = Text(reader, 19),
                SeriesId = ParseId(reader, 20),
                SeasonId = ParseId(reader, 21),
                AlbumId = ParseId(reader, 22)
            },
            DetachedUtc = reader.IsDBNull(23) ? null : ParseTime(reader.GetString(23)),
            DetachReason = Text(reader, 24),
            MirroredValue = reader.IsDBNull(25) ? null : reader.GetDouble(25),
            AttachedUtc = reader.IsDBNull(26) ? null : ParseTime(reader.GetString(26))
        };
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Every statement is built from this class's constants and numbered placeholders; values are always parameters.")]
    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static string Placeholders(int count)
        => string.Join(", ", Enumerable.Range(0, count).Select(i => string.Create(CultureInfo.InvariantCulture, $"$p{i}")));

    private static void AddList(SqliteCommand command, IEnumerable<string> values)
    {
        var i = 0;
        foreach (var value in values)
        {
            command.Parameters.AddWithValue(string.Create(CultureInfo.InvariantCulture, $"$p{i++}"), value);
        }
    }
}
