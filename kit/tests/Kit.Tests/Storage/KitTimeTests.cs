using System;
using Jellyfin.Plugin.Kit.Storage;
using Xunit;

namespace Jellyfin.Plugin.Kit.Tests.Storage;

/// <summary>
/// <see cref="KitTime"/>: stored and sent times are UTC (a time without a zone is UTC, never the server's local time),
/// and a record's "updated" time is the token a browser sends back cut to the millisecond.
/// </summary>
public sealed class KitTimeTests
{
    private static readonly DateTime Stored = new(2026, 3, 1, 12, 0, 0, 123, DateTimeKind.Utc);

    [Fact]
    public void ToUtc_KeepsAUtcTime_ConvertsALocalOne_AndTakesOneWithoutAKindAsUtc()
    {
        var unspecified = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Unspecified);
        var local = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Local);

        Assert.Equal((Stored.Ticks, DateTimeKind.Utc), (KitTime.ToUtc(Stored).Ticks, KitTime.ToUtc(Stored).Kind));
        Assert.Equal((unspecified.Ticks, DateTimeKind.Utc), (KitTime.ToUtc(unspecified).Ticks, KitTime.ToUtc(unspecified).Kind));
        Assert.Equal((local.ToUniversalTime().Ticks, DateTimeKind.Utc), (KitTime.ToUtc(local).Ticks, KitTime.ToUtc(local).Kind));
    }

    [Fact]
    public void ToMilliseconds_CutsWhatABrowserDoesNotKeep_InUtc()
    {
        var precise = Stored.AddTicks(4567);
        var unspecified = DateTime.SpecifyKind(precise, DateTimeKind.Unspecified);

        Assert.Equal(Stored, KitTime.ToMilliseconds(precise));
        Assert.Equal(DateTimeKind.Utc, KitTime.ToMilliseconds(unspecified).Kind);
        Assert.Equal(Stored, KitTime.ToMilliseconds(unspecified));
        Assert.Equal(Stored, KitTime.ToMilliseconds(Stored));
    }

    [Fact]
    public void MatchesToken_TakesTheStoredTime_ToTheTickOrCutToTheMillisecond()
    {
        var precise = Stored.AddTicks(4567);

        Assert.True(KitTime.MatchesToken(precise, precise));
        Assert.True(KitTime.MatchesToken(precise, Stored), "A browser sends the time back without what is below the millisecond.");
        Assert.True(KitTime.MatchesToken(precise, DateTime.SpecifyKind(Stored, DateTimeKind.Unspecified)), "A token without a zone is UTC.");
        Assert.True(KitTime.MatchesToken(precise, Stored.ToLocalTime()), "A token with an offset is the UTC time it names.");

        Assert.False(KitTime.MatchesToken(precise, precise.AddTicks(1)));
        Assert.False(KitTime.MatchesToken(precise, Stored.AddMilliseconds(1)));
        Assert.False(KitTime.MatchesToken(precise, Stored.AddMilliseconds(-1)));
        Assert.False(KitTime.MatchesToken(precise, Stored.AddTicks(1)), "A token with ticks of its own must be the stored time exactly.");
    }

    [Fact]
    public void NextToken_IsNow_ButAlwaysInALaterMillisecondThanThePreviousValue()
    {
        var precise = Stored.AddTicks(4567);
        var later = Stored.AddSeconds(5).AddTicks(11);

        Assert.Equal(later, KitTime.NextToken(precise, later));
        Assert.Equal(later, KitTime.NextToken(null, later));
        Assert.Equal(DateTimeKind.Utc, KitTime.NextToken(null, DateTime.SpecifyKind(later, DateTimeKind.Unspecified)).Kind);

        // Two changes within one millisecond, and a clock set back: the next whole millisecond after the previous value.
        Assert.Equal(Stored.AddMilliseconds(1), KitTime.NextToken(precise, precise.AddTicks(1)));
        Assert.Equal(Stored.AddMilliseconds(1), KitTime.NextToken(precise, Stored.AddHours(-1)));
        Assert.Equal(Stored.AddMilliseconds(1), KitTime.NextToken(Stored, Stored));
    }

    [Fact]
    public void ATokenReadBeforeAChange_NeverMatchesAfterIt()
    {
        var before = Stored.AddTicks(4567);
        var after = KitTime.NextToken(before, before.AddTicks(1));

        Assert.False(KitTime.MatchesToken(after, before));
        Assert.False(KitTime.MatchesToken(after, KitTime.ToMilliseconds(before)));
        Assert.True(KitTime.MatchesToken(after, KitTime.ToMilliseconds(after)));
    }
}
