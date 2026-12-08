using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Kit.Storage;

namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// The document of <c>data/tracknames/history.json</c>: the audit log of every change to a track's name and every
/// "Not a commentary", for the History tab and Undo, kept <see cref="AuditLog.KeepDays"/> days.
/// </summary>
internal sealed record HistoryDocument : IVersionedDocument
{
    /// <summary>The current schema version.</summary>
    public const int CurrentVersion = 1;

    /// <inheritdoc />
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Gets the entries, oldest first (in the order they were recorded).</summary>
    public IReadOnlyList<HistoryEntry> Entries { get; init; } = [];

    /// <summary>Gets document fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }

    /// <summary>Creates the empty document.</summary>
    /// <returns>The document.</returns>
    public static HistoryDocument CreateEmpty() => new();

    /// <summary>
    /// Gets a copy with entries added at the end.
    /// </summary>
    /// <param name="entries">The entries.</param>
    /// <returns>The new document, or the same instance for none.</returns>
    public HistoryDocument Append(IReadOnlyCollection<HistoryEntry> entries)
        => entries.Count == 0 ? this : this with { Entries = Entries.Concat(entries).ToList() };

    /// <summary>
    /// Gets a copy with an entry marked as undone by another.
    /// </summary>
    /// <param name="entryId">The entry undone.</param>
    /// <param name="undoneBy">The entry of the undo.</param>
    /// <returns>The new document, or the same instance when there is no such entry.</returns>
    public HistoryDocument MarkUndone(Guid entryId, Guid undoneBy)
        => Entries.Any(e => e.Id == entryId)
            ? this with { Entries = Entries.Select(e => e.Id == entryId ? e with { UndoneBy = undoneBy } : e).ToList() }
            : this;
}
