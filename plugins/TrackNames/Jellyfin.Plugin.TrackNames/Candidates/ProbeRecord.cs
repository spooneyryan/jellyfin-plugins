using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// A probe of a file's flags, kept so an unchanged file isn't probed again.
/// </summary>
internal sealed record ProbeRecord
{
    /// <summary>Gets the item whose file was probed.</summary>
    public Guid ItemId { get; init; }

    /// <summary>Gets the outcome (<see cref="ProbeOutcomes"/>).</summary>
    public string Outcome { get; init; } = string.Empty;

    /// <summary>Gets the positions the file marks as a commentary.</summary>
    public IReadOnlyList<int> Commentary { get; init; } = [];

    /// <summary>Gets the positions the file marks as for the visually impaired.</summary>
    public IReadOnlyList<int> VisualImpaired { get; init; } = [];

    /// <summary>Gets the file the probe read; an unchanged file isn't probed again.</summary>
    public FileIdentity? File { get; init; }

    /// <summary>Gets when it ran.</summary>
    public DateTime ProbedUtc { get; init; }

    /// <summary>Gets why there are no flags, when there are none.</summary>
    public string? Detail { get; init; }
}
