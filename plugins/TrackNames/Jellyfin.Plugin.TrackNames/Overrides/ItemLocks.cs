using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// One lock per item, for the read-modify-writes of an item's stream rows: a rename, a reset and each re-apply
/// (Jellyfin's probe through the stream-saving step, the library's events, the startup pass and the daily task). Without
/// it, a re-apply that read the rows before a rename could write the old names back after it, or a rename could write
/// rows read before a probe over the probe's.
/// </summary>
/// <remarks>A lock lives while someone holds or waits for it, so the table holds only the items in use.</remarks>
internal sealed class ItemLocks
{
    private readonly Dictionary<Guid, Entry> _locks = [];

    /// <summary>Gets how many items are locked or waited for, for the tests.</summary>
    public int Count
    {
        get
        {
            lock (_locks)
            {
                return _locks.Count;
            }
        }
    }

    /// <summary>
    /// Waits for an item's lock.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The lock, released when disposed.</returns>
    public async Task<IDisposable> LockAsync(Guid itemId, CancellationToken cancellationToken)
    {
        var entry = Take(itemId);
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Return(itemId, entry);
            throw;
        }

        return new Held(this, itemId, entry);
    }

    /// <summary>
    /// Waits for an item's lock on this thread, at most a while: for Jellyfin's own threads, which must never wait long.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="timeout">How long at most.</param>
    /// <returns>The lock, released when disposed; null when the time ran out.</returns>
    public IDisposable? TryLock(Guid itemId, TimeSpan timeout)
    {
        var entry = Take(itemId);
        bool taken;
        try
        {
            taken = entry.Semaphore.Wait(timeout);
        }
        catch
        {
            Return(itemId, entry);
            throw;
        }

        if (!taken)
        {
            Return(itemId, entry);
            return null;
        }

        return new Held(this, itemId, entry);
    }

    private Entry Take(Guid itemId)
    {
        lock (_locks)
        {
            if (!_locks.TryGetValue(itemId, out var entry))
            {
                _locks[itemId] = entry = new Entry();
            }

            entry.Users++;
            return entry;
        }
    }

    private void Return(Guid itemId, Entry entry)
    {
        lock (_locks)
        {
            if (--entry.Users == 0)
            {
                _locks.Remove(itemId);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int Users { get; set; }
    }

    private sealed class Held(ItemLocks owner, Guid itemId, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                entry.Semaphore.Release();
                owner.Return(itemId, entry);
            }
        }
    }
}
