using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Kit.Storage;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// The document of <c>data/tracknames/dismissed.json</c>: the items an administrator marked "Not a commentary", which
/// no scan lists again. Kept apart from the candidates so a dismissal doesn't rewrite the whole list.
/// </summary>
internal sealed record DismissalsDocument : IVersionedDocument
{
    /// <summary>The current schema version.</summary>
    public const int CurrentVersion = 1;

    /// <inheritdoc />
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Gets the dismissed items, in the order they were dismissed.</summary>
    public IReadOnlyList<DismissalRecord> Dismissed { get; init; } = [];

    /// <summary>Gets document fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }

    /// <summary>Creates the empty document.</summary>
    /// <returns>The document.</returns>
    public static DismissalsDocument CreateEmpty() => new();
}
