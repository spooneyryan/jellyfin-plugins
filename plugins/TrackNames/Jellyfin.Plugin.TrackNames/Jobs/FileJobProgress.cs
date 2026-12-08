namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// How far a running MP4 job's long step is (the read of the original, the copy, the read of the copy), kept in memory
/// only and sent with the job.
/// </summary>
/// <param name="State">The step: <see cref="FileJobState.Checking"/> (the read of the original),
/// <see cref="FileJobState.Writing"/> (the copy), <see cref="FileJobState.Verifying"/> (the read of the copy) or
/// <see cref="FileJobState.Swapping"/>.</param>
/// <param name="Percent">How much of the step is done, 0 to 100; null when it can't be told.</param>
/// <param name="RemainingSeconds">About how long the step still takes, from its pace so far; null until it can be told.</param>
/// <param name="EstimatedSeconds">About how long the whole read, copy and check take for this file, at most (from its
/// size).</param>
internal sealed record FileJobProgress(FileJobState State, int? Percent, int? RemainingSeconds, long? EstimatedSeconds);
