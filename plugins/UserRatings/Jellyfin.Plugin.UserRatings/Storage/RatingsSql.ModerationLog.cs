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
/// The statements of the moderation log and the Moderation list.
/// </summary>
internal static partial class RatingsSql
{
    /// <summary>
    /// Whether a moderation log row about a user has an action.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">Its transaction, if any.</param>
    /// <param name="targetUserId">The user.</param>
    /// <param name="action">The action.</param>
    /// <returns>Whether one has.</returns>
    public static bool HasModerationAction(SqliteConnection connection, SqliteTransaction? transaction, Guid targetUserId, string action)
    {
        using var command = Command(connection, transaction, "SELECT EXISTS (SELECT 1 FROM ModerationLog WHERE TargetUserId = $UserId AND Action = $Action);");
        command.Parameters.AddWithValue("$UserId", Id(targetUserId));
        command.Parameters.AddWithValue("$Action", action);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>
    /// Appends a moderation log row.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="entry">The row.</param>
    /// <returns>Its number.</returns>
    public static long AppendModerationLog(SqliteConnection connection, SqliteTransaction transaction, ModerationLogRecord entry)
    {
        using var command = Command(
            connection,
            transaction,
            "INSERT INTO ModerationLog (AtUtc, ActorUserId, Action, RatingId, TargetUserId, ItemId, Reason, TextSnapshot, SnapshotExpiresUtc, Details) "
            + "VALUES ($AtUtc, $ActorUserId, $Action, $RatingId, $TargetUserId, $ItemId, $Reason, $TextSnapshot, $SnapshotExpiresUtc, $Details); "
            + "SELECT last_insert_rowid();");
        command.Parameters.AddWithValue("$AtUtc", Time(entry.AtUtc));
        command.Parameters.AddWithValue("$ActorUserId", Id(entry.ActorUserId));
        command.Parameters.AddWithValue("$Action", entry.Action);
        command.Parameters.AddWithValue("$RatingId", Id(entry.RatingId));
        command.Parameters.AddWithValue("$TargetUserId", Id(entry.TargetUserId));
        command.Parameters.AddWithValue("$ItemId", Id(entry.ItemId));
        command.Parameters.AddWithValue("$Reason", (object?)entry.Reason ?? DBNull.Value);
        command.Parameters.AddWithValue("$TextSnapshot", (object?)entry.TextSnapshot ?? DBNull.Value);
        command.Parameters.AddWithValue("$SnapshotExpiresUtc", Time(entry.SnapshotExpiresUtc));
        command.Parameters.AddWithValue("$Details", (object?)entry.Details ?? DBNull.Value);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Deletes the moderation log's rows written before a time (<c>ModerationLogDays</c>): the daily
    /// maintenance's retention. The writable connection has <c>secure_delete</c>, so their bytes are overwritten.
    /// </summary>
    /// <param name="connection">The writer's connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="cutoffUtc">Rows whose <c>AtUtc</c> is before this go; one at it stays.</param>
    /// <param name="removalsCutoffUtc">A row a restore reads (<c>RemoveText</c>, <c>RemoveEntry</c>, <c>ImportEnvelope</c>,
    /// <c>StartEmpty</c>) goes only before this one too; null for <paramref name="cutoffUtc"/>.</param>
    /// <returns>How many rows went.</returns>
    public static int DeleteModerationLogBefore(SqliteConnection connection, SqliteTransaction transaction, DateTime cutoffUtc, DateTime? removalsCutoffUtc = null)
    {
        // AtUtc is always Time()'s fixed-width ISO-8601 UTC text, so the text order is the time order. A row a restore reads
        // stays while a kept snapshot is older than it: a moderator's removal (the restore removes the review again from it),
        // an envelope import's (a Replace says the log before it is the file's, and an import of this server's own export
        // that its ledger rows are this server's) and a Start empty (the restore says deletions may be back).
        var removals = removalsCutoffUtc is { } r && r < cutoffUtc ? r : cutoffUtc;
        using var command = Command(
            connection,
            transaction,
            "DELETE FROM ModerationLog WHERE AtUtc < $Cutoff AND (Action NOT IN ($RemoveText, $RemoveEntry, $ImportEnvelope, $StartEmpty) OR AtUtc < $Removals);");
        command.Parameters.AddWithValue("$Cutoff", Time(cutoffUtc));
        command.Parameters.AddWithValue("$Removals", Time(removals));
        command.Parameters.AddWithValue("$RemoveText", RatingValues.ModerationAction.RemoveText);
        command.Parameters.AddWithValue("$RemoveEntry", RatingValues.ModerationAction.RemoveEntry);
        command.Parameters.AddWithValue("$ImportEnvelope", RatingValues.ModerationAction.ImportEnvelope);
        command.Parameters.AddWithValue("$StartEmpty", RatingValues.ModerationAction.StartEmpty);
        return command.ExecuteNonQuery();
    }

    /// <summary>Reads every moderation log row's id, time, action and rating, oldest first (a restore's comparison).</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">Its transaction, if any.</param>
    /// <returns>The rows, with only those four fields.</returns>
    public static List<ModerationLogRecord> ModerationLogKeys(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var rows = new List<ModerationLogRecord>();
        using var command = Command(connection, transaction, "SELECT Id, AtUtc, Action, RatingId FROM ModerationLog ORDER BY Id;");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new ModerationLogRecord { Id = reader.GetInt64(0), AtUtc = ParseTime(reader.GetString(1)), Action = reader.GetString(2), RatingId = ParseId(reader, 3) });
        }

        return rows;
    }

    /// <summary>Reads a page of the moderation log, newest first.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="startIndex">Rows to skip.</param>
    /// <param name="limit">Rows to return.</param>
    /// <param name="action">Only rows of this action, or null for all.</param>
    /// <returns>The rows.</returns>
    public static List<ModerationLogRecord> ModerationLog(SqliteConnection connection, int startIndex, int limit, string? action = null)
    {
        using var command = Command(
            connection,
            null,
            "SELECT Id, AtUtc, ActorUserId, Action, RatingId, TargetUserId, ItemId, Reason, TextSnapshot, SnapshotExpiresUtc, Details FROM ModerationLog "
            + (action is null ? string.Empty : "WHERE Action = $Action ")
            + "ORDER BY Id DESC LIMIT $Limit OFFSET $Offset;");
        command.Parameters.AddWithValue("$Limit", limit);
        command.Parameters.AddWithValue("$Offset", startIndex);
        if (action is not null)
        {
            command.Parameters.AddWithValue("$Action", action);
        }

        var result = new List<ModerationLogRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new ModerationLogRecord
            {
                Id = reader.GetInt64(0),
                AtUtc = ParseTime(reader.GetString(1)),
                ActorUserId = ParseId(reader, 2),
                Action = reader.GetString(3),
                RatingId = ParseId(reader, 4),
                TargetUserId = ParseId(reader, 5),
                ItemId = ParseId(reader, 6),
                Reason = reader.IsDBNull(7) ? null : reader.GetString(7),
                TextSnapshot = reader.IsDBNull(8) ? null : reader.GetString(8),
                SnapshotExpiresUtc = reader.IsDBNull(9) ? null : ParseTime(reader.GetString(9)),
                Details = reader.IsDBNull(10) ? null : reader.GetString(10)
            });
        }

        return result;
    }

    /// <summary>Counts the moderation log's rows.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="action">Only rows of this action, or null for all.</param>
    /// <returns>The count.</returns>
    public static int CountModerationLog(SqliteConnection connection, string? action)
    {
        using var command = Command(connection, null, "SELECT COUNT(*) FROM ModerationLog" + (action is null ? ";" : " WHERE Action = $Action;"));
        if (action is not null)
        {
            command.Parameters.AddWithValue("$Action", action);
        }

        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Counts the moderation log's rows written before a time (the Settings tab's dry run of
    /// <c>ModerationLogDays</c>).</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="cutoffUtc">The time.</param>
    /// <returns>The count.</returns>
    public static int CountModerationLogBefore(SqliteConnection connection, DateTime cutoffUtc)
    {
        using var command = Command(connection, null, "SELECT COUNT(*) FROM ModerationLog WHERE AtUtc < $Cutoff;");
        command.Parameters.AddWithValue("$Cutoff", Time(cutoffUtc));
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Reads the rows of the Moderation list by the filters the database applies, the row changed last first.</summary>
    /// <param name="connection">A reader's connection.</param>
    /// <param name="warnings">Where a stored value read tolerantly is reported.</param>
    /// <param name="userId">Only this member's rows, or null.</param>
    /// <param name="itemId">Only the rows on this item, or null.</param>
    /// <param name="hasText">Only rows with (true) or without (false) a review, or null.</param>
    /// <param name="detached">Only detached (true) or attached (false) rows, or null.</param>
    /// <param name="sinceUtc">Only rows changed at or after this time, or null.</param>
    /// <param name="startIndex">The page's first row (with a limit).</param>
    /// <param name="limit">The page's size, or null for every row.</param>
    /// <returns>The rows and how many the filters match.</returns>
    public static (List<RatingRecord> Rows, int Total) ForModeration(SqliteConnection connection, RatingsRowWarnings? warnings, Guid? userId, Guid? itemId, bool? hasText, bool? detached, DateTime? sinceUtc, int startIndex, int? limit)
    {
        var (clause, parameters) = ModerationWhere(userId, itemId, hasText, detached, sinceUtc);
        if (limit is not { } take)
        {
            var all = Ratings(connection, null, warnings, clause + "ORDER BY UpdatedUtc DESC, Id;", parameters);
            return (all, all.Count);
        }

        var page = Ratings(
            connection,
            null,
            warnings,
            clause + string.Create(CultureInfo.InvariantCulture, $"ORDER BY UpdatedUtc DESC, Id LIMIT {take} OFFSET {startIndex};"),
            parameters);
        using var count = Command(connection, null, "SELECT COUNT(*) FROM Ratings " + clause + ";");
        foreach (var (name, value) in parameters)
        {
            count.Parameters.AddWithValue(name, value);
        }

        return (page, Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture));
    }

    // The Moderation list's filters the database applies (UpdatedUtc is stored in the round-trip format, so text order is
    // time order).
    private static (string Clause, (string Name, object Value)[] Parameters) ModerationWhere(Guid? userId, Guid? itemId, bool? hasText, bool? detached, DateTime? sinceUtc)
    {
        var where = new List<string>();
        var parameters = new List<(string Name, object Value)>();
        if (userId is { } user)
        {
            where.Add("UserId = $UserId");
            parameters.Add(("$UserId", Id(user)));
        }

        if (itemId is { } item)
        {
            where.Add("ItemId = $ItemId");
            parameters.Add(("$ItemId", Id(item)));
        }

        if (hasText is { } text)
        {
            where.Add(text ? "ReviewText IS NOT NULL" : "ReviewText IS NULL");
        }

        if (detached is { } isDetached)
        {
            where.Add(isDetached ? "DetachedUtc IS NOT NULL" : "DetachedUtc IS NULL");
        }

        if (sinceUtc is { } since)
        {
            where.Add("UpdatedUtc >= $Since");
            parameters.Add(("$Since", Time(since)));
        }

        var clause = where.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", where) + " ";
        return (clause, [.. parameters]);
    }
}
