using System;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// What a pass over every kept name did (<see cref="OverrideApplier.RunPassAsync"/>): at startup and in the daily task.
/// </summary>
internal sealed record OverridePassResult
{
    /// <summary>Gets why it ran: <c>Startup</c> or <c>Daily</c>.</summary>
    public required string Reason { get; init; }

    /// <summary>Gets when it started.</summary>
    public DateTime StartedUtc { get; init; }

    /// <summary>Gets when it ended.</summary>
    public DateTime FinishedUtc { get; init; }

    /// <summary>Gets how many items it checked.</summary>
    public int Items { get; init; }

    /// <summary>Gets how many items' rows it had to write: the names weren't shown.</summary>
    public int Rewritten { get; init; }

    /// <summary>Gets how many names went stale.</summary>
    public int Stale { get; init; }

    /// <summary>Gets how many names went because the file says them now.</summary>
    public int Dropped { get; init; }

    /// <summary>Gets how many items were found gone from the library (orphaned).</summary>
    public int Orphaned { get; init; }

    /// <summary>Gets how many orphaned items' records were removed, after <see cref="OverrideRules.OrphanDays"/> days.</summary>
    public int Pruned { get; init; }

    /// <summary>Gets how many items it couldn't check: their file can't be told (no size or time) or an error.</summary>
    public int Skipped { get; init; }

    /// <summary>Gets how it ended: <c>Completed</c>, <c>Cancelled</c> or <c>Failed</c>.</summary>
    public string Outcome { get; init; } = "Completed";
}
