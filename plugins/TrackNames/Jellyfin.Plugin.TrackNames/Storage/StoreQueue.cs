using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Storage;

/// <summary>
/// One queue of changes to a kit JSON store (its <c>UpdateAsync</c>): every change runs in order, and every change already waiting when a write
/// starts goes into that one write, so a burst of changes costs a few writes, not one each. A change that throws is
/// left out of the write and fails alone. <c>overrides.json</c> and <c>history.json</c> write through one each.
/// </summary>
/// <typeparam name="TDoc">The document type.</typeparam>
internal sealed class StoreQueue<TDoc>
    where TDoc : class, IVersionedDocument
{
    private readonly Func<Func<TDoc, TDoc>, CancellationToken, Task<TDoc>> _update;
    private readonly ILogger _logger;
    private readonly string _what;
    private readonly object _gate = new();
    private List<Pending> _waiting = [];
    private Task _last = Task.CompletedTask;
    private bool _draining;
    private long _batches;

    /// <summary>
    /// Initializes a new instance of the <see cref="StoreQueue{TDoc}"/> class.
    /// </summary>
    /// <param name="update">The store's <c>UpdateAsync</c>: changes the document and writes it.</param>
    /// <param name="logger">Where a failed background change is logged.</param>
    /// <param name="what">What the store holds, for the log ("its kept track names").</param>
    public StoreQueue(Func<Func<TDoc, TDoc>, CancellationToken, Task<TDoc>> update, ILogger logger, string what)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(logger);
        _update = update;
        _logger = logger;
        _what = what ?? string.Empty;
    }

    /// <summary>Gets how many times the queue went to the store: once for every change waiting then, however many.</summary>
    public long Batches => Interlocked.Read(ref _batches);

    /// <summary>
    /// Changes the document after every change queued before, and waits for it to be written.
    /// </summary>
    /// <param name="change">The change, as the store's <c>UpdateAsync</c> takes it.</param>
    /// <param name="cancellationToken">Stops waiting for the change; a write that started finishes.</param>
    /// <returns>The document after the change.</returns>
    /// <exception cref="Kit.Api.PluginException">503: the store is read-only or the write failed.</exception>
    public Task<TDoc> UpdateAsync(Func<TDoc, TDoc> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        return Queue(change, what: null, written: null).WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Queues a change, written on a pool thread after every change queued before; a failure is logged, never thrown.
    /// </summary>
    /// <param name="change">The change.</param>
    /// <param name="what">What it is, for the log.</param>
    /// <param name="written">Runs once the change is written, before the returned task and <see cref="FlushAsync"/> end
    /// (so what it queues elsewhere is queued by then); never when the change failed. A throw is logged.</param>
    /// <returns>A task that ends with whether the change was written; it never faults.</returns>
    public Task<bool> Enqueue(Func<TDoc, TDoc> change, string what, Action? written = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        return Queue(change, what ?? string.Empty, written).ContinueWith(static t => t.IsCompletedSuccessfully, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Gets a task that ends when every change queued so far was written or failed.
    /// </summary>
    /// <returns>The task; it never faults.</returns>
    public Task FlushAsync()
    {
        lock (_gate)
        {
            return _last;
        }
    }

    // A change waits for the changes before it; one drain on a pool thread at a time writes every change waiting, in
    // order, in one write.
    private Task<TDoc> Queue(Func<TDoc, TDoc> change, string? what, Action? written)
    {
        var pending = new Pending(change, what, written, new TaskCompletionSource<TDoc>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            _waiting.Add(pending);
            _last = pending.Done.Task.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (!_draining)
            {
                _draining = true;
                _ = Task.Run(DrainAsync);
            }
        }

        return pending.Done.Task;
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            List<Pending> batch;
            lock (_gate)
            {
                if (_waiting.Count == 0)
                {
                    _draining = false;
                    return;
                }

                batch = _waiting;
                _waiting = [];
            }

            var failed = new Dictionary<Pending, Exception>();
            try
            {
                var document = await _update(
                    current =>
                    {
                        failed.Clear();
                        foreach (var pending in batch)
                        {
                            try
                            {
                                current = pending.Change(current);
                            }
                            catch (Exception ex)
                            {
                                failed[pending] = ex;
                            }
                        }

                        return current;
                    },
                    CancellationToken.None).ConfigureAwait(false);
                Interlocked.Increment(ref _batches);
                foreach (var pending in batch)
                {
                    if (failed.TryGetValue(pending, out var error))
                    {
                        Fail(pending, error);
                    }
                    else
                    {
                        Written(pending);
                        pending.Done.TrySetResult(document);
                    }
                }
            }
            catch (Exception ex)
            {
                foreach (var pending in batch)
                {
                    Fail(pending, failed.TryGetValue(pending, out var own) ? own : ex);
                }
            }
        }
    }

    private void Written(Pending pending)
    {
        try
        {
            pending.Written?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Track Names saved a change to {What} ({Change}) but what follows it failed", _what, pending.What);
        }
    }

    private void Fail(Pending pending, Exception error)
    {
        if (pending.What is not null)
        {
            _logger.LogWarning(error, "Track Names couldn't save a change to {What} ({Change})", _what, pending.What);
        }

        pending.Done.TrySetException(error);
    }

    private sealed class Pending(Func<TDoc, TDoc> change, string? what, Action? written, TaskCompletionSource<TDoc> done)
    {
        public Func<TDoc, TDoc> Change { get; } = change;

        public string? What { get; } = what;

        public Action? Written { get; } = written;

        public TaskCompletionSource<TDoc> Done { get; } = done;
    }
}
