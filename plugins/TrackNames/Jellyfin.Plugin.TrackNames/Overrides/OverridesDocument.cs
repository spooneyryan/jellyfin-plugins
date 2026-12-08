using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Kit.Storage;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// The document of <c>data/tracknames/overrides.json</c>: the names the plugin keeps in Jellyfin, by item (one version:
/// one file). Jellyfin forgets them each time it reads a file again; this is what puts them back.
/// </summary>
internal sealed record OverridesDocument : IVersionedDocument
{
    /// <summary>The current schema version.</summary>
    public const int CurrentVersion = 1;

    /// <inheritdoc />
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Gets the items with kept names, by item id.</summary>
    public IReadOnlyDictionary<Guid, OverrideItemRecord> Items { get; init; } = new Dictionary<Guid, OverrideItemRecord>();

    /// <summary>Gets document fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }

    /// <summary>Creates the empty document.</summary>
    /// <returns>The document.</returns>
    public static OverridesDocument CreateEmpty() => new();

    /// <summary>
    /// Gets a copy with one item's record replaced, added, or (null) removed.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="record">Its record; null removes it.</param>
    /// <returns>The new document.</returns>
    public OverridesDocument WithItem(Guid itemId, OverrideItemRecord? record)
    {
        var items = new Dictionary<Guid, OverrideItemRecord>(Items);
        if (record is null || record.Tracks.Count == 0)
        {
            items.Remove(itemId);
        }
        else
        {
            items[itemId] = record;
        }

        return this with { Items = items };
    }
}
