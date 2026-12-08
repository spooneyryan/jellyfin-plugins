using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// An item marked "Not a commentary".
/// </summary>
internal sealed record DismissalRecord
{
    /// <summary>Gets the item's id.</summary>
    public Guid ItemId { get; init; }

    /// <summary>Gets the item's name when it was dismissed (an episode's with its series').</summary>
    public string? Name { get; init; }

    /// <summary>Gets the file as it was when it was dismissed: its path, size and last-write time. The dismissal stays
    /// when the file changes; this tells the list that it did.</summary>
    public FileIdentity? File { get; init; }

    /// <summary>Gets when.</summary>
    public DateTime DismissedUtc { get; init; }

    /// <summary>Gets the administrator who dismissed it; null for an API key.</summary>
    public Guid? DismissedBy { get; init; }

    /// <summary>Gets fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}
