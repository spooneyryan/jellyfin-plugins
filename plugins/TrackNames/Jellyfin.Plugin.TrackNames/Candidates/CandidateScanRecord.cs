using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// How a scan went.
/// </summary>
internal sealed record CandidateScanRecord
{
    /// <summary>A scan that ran to the end.</summary>
    public const string Completed = "Completed";

    /// <summary>A scan that was stopped; the candidates are the previous scan's.</summary>
    public const string Cancelled = "Cancelled";

    /// <summary>A scan that failed; the candidates are the previous scan's.</summary>
    public const string Failed = "Failed";

    /// <summary>Gets when it started.</summary>
    public DateTime StartedUtc { get; init; }

    /// <summary>Gets when it ended.</summary>
    public DateTime FinishedUtc { get; init; }

    /// <summary>Gets <see cref="Completed"/>, <see cref="Cancelled"/> or <see cref="Failed"/>.</summary>
    public string Outcome { get; init; } = Completed;

    /// <summary>Gets the files (item versions) read.</summary>
    public int Files { get; init; }

    /// <summary>Gets the audio tracks read.</summary>
    public int Tracks { get; init; }

    /// <summary>Gets the files with candidate tracks, dismissed ones not counted.</summary>
    public int Candidates { get; init; }

    /// <summary>Gets the candidate tracks.</summary>
    public int CandidateTracks { get; init; }

    /// <summary>Gets the files left out because they were dismissed.</summary>
    public int Dismissed { get; init; }

    /// <summary>Gets the files probed for their flags.</summary>
    public int Probed { get; init; }

    /// <summary>Gets the files whose earlier probe was used (unchanged since).</summary>
    public int ProbesReused { get; init; }

    /// <summary>Gets the probes without flags (file missing, ffprobe failed or timed out, tracks changed).</summary>
    public int ProbesWithoutFlags { get; init; }

    /// <summary>Gets the files whose streams couldn't be read.</summary>
    public int ReadErrors { get; init; }

    /// <summary>Gets the time reading the library took, in milliseconds.</summary>
    public long ReadMs { get; init; }

    /// <summary>Gets the time the probes took, in milliseconds.</summary>
    public long ProbeMs { get; init; }

    /// <summary>Gets the whole scan's time, in milliseconds.</summary>
    public long TotalMs { get; init; }

    /// <summary>Gets a failed scan's error.</summary>
    public string? Error { get; init; }

    /// <summary>Gets fields this version doesn't know, kept on a round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}
