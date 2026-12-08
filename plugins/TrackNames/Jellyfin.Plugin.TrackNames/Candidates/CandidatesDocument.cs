using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// The document of <c>data/tracknames/candidates.json</c>: the last scan's candidates, the flags it read, and how it
/// went. Every completed scan replaces them; the dismissals are in <see cref="DismissalsDocument"/>.
/// </summary>
internal sealed record CandidatesDocument : IVersionedDocument
{
    /// <summary>The current schema version.</summary>
    public const int CurrentVersion = 1;

    /// <inheritdoc />
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Gets how the last scan went; null before the first.</summary>
    public CandidateScanRecord? LastScan { get; init; }

    /// <summary>Gets the candidates the last completed scan found, highest score first.</summary>
    public IReadOnlyList<CandidateRecord> Candidates { get; init; } = [];

    /// <summary>Gets the last probe of each file the last scan probed or could have (a file with a track after the
    /// first that looks unnamed), listed or not: an unchanged file isn't probed again.</summary>
    public IReadOnlyList<ProbeRecord> Probes { get; init; } = [];

    /// <summary>Gets document fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }

    /// <summary>Creates the empty document.</summary>
    /// <returns>The document.</returns>
    public static CandidatesDocument CreateEmpty() => new();
}
