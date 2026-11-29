using System;

namespace Jellyfin.Plugin.Kit.Storage;

/// <summary>
/// The time rules the plugins' stores and APIs share: every stored and sent time is UTC, and a record's "updated" time
/// doubles as the token a client sends back with an edit (<c>IfUpdatedAt</c>) to say which version it changed.
/// </summary>
/// <remarks>
/// A browser keeps a time to the millisecond only (a JavaScript <c>Date</c>), while .NET keeps 100 ns ticks. So a
/// token matches the stored time exactly or cut to the millisecond (<see cref="MatchesToken"/>), and every change
/// moves the stored time into a later millisecond (<see cref="NextToken"/>), so a token read before a change never
/// matches after it.
/// </remarks>
internal static class KitTime
{
    /// <summary>
    /// Reads a time as UTC: a UTC time as it is, a local one (JSON with an offset reads as local) converted, and one
    /// without a kind (JSON without <c>Z</c> or offset, a file edited by hand or written by another tool) taken as UTC,
    /// never as the server's local time.
    /// </summary>
    /// <param name="value">The time as read.</param>
    /// <returns>The time, with <see cref="DateTimeKind.Utc"/>.</returns>
    public static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    /// <summary>
    /// Cuts a time to the whole millisecond, in UTC (<see cref="ToUtc"/>): what a browser sends back for it.
    /// </summary>
    /// <param name="value">The time.</param>
    /// <returns>The UTC time, to the millisecond.</returns>
    public static DateTime ToMilliseconds(DateTime value)
    {
        var ticks = ToUtc(value).Ticks;
        return new DateTime(ticks - (ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    /// <summary>
    /// Tells whether a client's edit token is the record's stored time, so the record is unchanged since the client
    /// read it: the same tick, or, for a token with nothing below the millisecond, the stored time cut to the
    /// millisecond. Both are compared as UTC (<see cref="ToUtc"/>).
    /// </summary>
    /// <param name="stored">The record's stored "updated" time.</param>
    /// <param name="given">The client's token.</param>
    /// <returns><c>true</c> when the record is unchanged since the client read it.</returns>
    public static bool MatchesToken(DateTime stored, DateTime given)
    {
        var token = ToUtc(given).Ticks;
        var current = ToUtc(stored).Ticks;
        return token == current
            || (token % TimeSpan.TicksPerMillisecond == 0 && token == current - (current % TimeSpan.TicksPerMillisecond));
    }

    /// <summary>
    /// Gets the "updated" time of a change: now, but always in a later millisecond than the record's previous value,
    /// so no token read before the change matches after it (<see cref="MatchesToken"/>), also for two changes within
    /// one millisecond or after the clock was set back.
    /// </summary>
    /// <param name="previous">The record's current "updated" time, or <c>null</c> for a new record.</param>
    /// <param name="now">The time of the change.</param>
    /// <returns>The new value, UTC.</returns>
    public static DateTime NextToken(DateTime? previous, DateTime now)
    {
        var after = ToUtc(now).Ticks;
        if (previous is not { } before)
        {
            return new DateTime(after, DateTimeKind.Utc);
        }

        var ticks = ToUtc(before).Ticks;
        var earliest = ticks - (ticks % TimeSpan.TicksPerMillisecond) + TimeSpan.TicksPerMillisecond;
        return new DateTime(Math.Max(after, earliest), DateTimeKind.Utc);
    }
}
