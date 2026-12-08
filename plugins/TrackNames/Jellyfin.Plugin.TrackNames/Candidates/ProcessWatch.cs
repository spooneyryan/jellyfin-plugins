using System;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// How a long run (the MP4 writer's copy and its read check) is watched: its time limit, how long it may go without
/// reading or writing a byte before it counts as stuck and is killed, and where the bytes it has read and written so far
/// are reported (the process's own I/O counters: Windows' <c>GetProcessIoCounters</c>, Linux's
/// <c>/proc/&lt;pid&gt;/io</c>; nothing where neither is there, and then no stall is told either).
/// </summary>
/// <param name="Timeout">How long it may run in all.</param>
/// <param name="StallTimeout">How long it may go without any I/O; null for no limit.</param>
/// <param name="Progress">Gets the bytes read and written so far, every <see cref="Interval"/>.</param>
internal sealed record ProcessWatch(TimeSpan Timeout, TimeSpan? StallTimeout, Action<long>? Progress)
{
    /// <summary>Gets how often the counters are read.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMilliseconds(500);
}
