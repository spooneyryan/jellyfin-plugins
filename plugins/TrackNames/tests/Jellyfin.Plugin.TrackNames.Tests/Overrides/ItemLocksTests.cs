using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Overrides;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Overrides;

/// <summary>One lock per item: the same item one at a time, other items free, a bounded wait for Jellyfin's threads.</summary>
public sealed class ItemLocksTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheSameItem_IsOneAtATime_OtherItemsAreFree()
    {
        var locks = new ItemLocks();
        var item = Guid.NewGuid();
        var first = await locks.LockAsync(item, Ct);

        var second = locks.LockAsync(item, Ct);
        var other = await locks.LockAsync(Guid.NewGuid(), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await Task.Delay(100, Ct);
        Assert.False(second.IsCompleted);

        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Dispose();
        other.Dispose();
        Assert.Equal(0, locks.Count);
    }

    [Fact]
    public async Task TryLock_GivesUpAfterTheTimeout()
    {
        var locks = new ItemLocks();
        var item = Guid.NewGuid();
        using (await locks.LockAsync(item, Ct))
        {
            Assert.Null(await Task.Run(() => locks.TryLock(item, TimeSpan.FromMilliseconds(50)), Ct));
        }

        using var held = locks.TryLock(item, TimeSpan.FromMilliseconds(50));
        Assert.NotNull(held);
    }

    [Fact]
    public async Task ACancelledWait_LeavesNothingBehind()
    {
        var locks = new ItemLocks();
        var item = Guid.NewGuid();
        var held = await locks.LockAsync(item, Ct);
        using var cancel = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => locks.LockAsync(item, cancel.Token));
        held.Dispose();
        held.Dispose();

        Assert.Equal(0, locks.Count);
    }

    [Fact]
    public async Task ManyWriters_NeverOverlap()
    {
        var locks = new ItemLocks();
        var item = Guid.NewGuid();
        var inside = 0;
        var overlapped = false;

        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(
            async () =>
            {
                using (await locks.LockAsync(item, Ct))
                {
                    overlapped |= Interlocked.Increment(ref inside) > 1;
                    await Task.Yield();
                    Interlocked.Decrement(ref inside);
                }
            },
            Ct)));

        Assert.False(overlapped);
        Assert.Equal(0, locks.Count);
    }
}
