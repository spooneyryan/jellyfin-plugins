using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kit.Sqlite;

internal sealed partial class SqliteDatabase
{
    // SQLITE_BUSY or SQLITE_LOCKED once the command timeout ran out: 503 with the path-free Busy, one Warning without a
    // stack trace, and nothing marked (a lock says nothing about the data).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private PluginException Busy(SqliteException ex, string what)
    {
        _logger.LogWarning(
            "Another connection kept {File} locked for more than {Seconds} s ({Error}); the {What} was refused with 503 and nothing was changed",
            FilePath,
            CommandTimeoutSeconds,
            DescribeSqliteError(ex),
            what);
        return new PluginException(PluginErrorKind.Unavailable, SqliteMessages.Busy, ex);
    }

    // The writer lock, waited for with what is left of the command timeout since the write began (an open may have used
    // some of it): writes queued behind a busy one answer 503 Busy within about 5 s each.
    private async Task WaitForWriterAsync(long begun, CancellationToken cancellationToken)
    {
        var left = TimeSpan.FromSeconds(CommandTimeoutSeconds) - Stopwatch.GetElapsedTime(begun);
        if (await _writeLock.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        _logger.LogInformation(
            "A write to {File} waited {Seconds} s for the writes before it and was refused with 503; nothing was changed",
            FilePath,
            CommandTimeoutSeconds);
        throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.Busy);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private T WriteCore<T>(Func<SqliteConnection, SqliteTransaction, T> write, bool commit)
    {
        EnterShared();
        try
        {
            using var connection = OpenConnection(PooledConnectionString(), WritablePragmas);
            using var transaction = connection.BeginTransaction();
            var result = write(connection, transaction);
            if (commit)
            {
                transaction.Commit();
            }
            else
            {
                transaction.Rollback();
            }

            return result;
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            MarkCorrupt(DescribeSqliteError(ex), ex);
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.Corrupt, ex);
        }
        catch (SqliteException ex) when (IsBusy(ex))
        {
            throw Busy(ex, "write");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteFull or SqliteIoErr)
        {
            _logger.LogError(ex, "A write to {File} failed on disk; it was rolled back", FilePath);
            throw new PluginException(PluginErrorKind.Unavailable, SqliteMessages.WriteFailed, ex);
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    // Under _checkpointLock: the round running now, or a new one started on the thread pool.
    private Task<bool> StartCheckpointRoundLocked()
    {
        if (_checkpointRound is { } running)
        {
            return running.Task;
        }

        var round = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _checkpointRound = round;
        _ = Task.Run(() => RunCheckpointRoundAsync(round));
        return round.Task;
    }

    // After a write's commit: a checkpoint still pending, whose round's tries ran out, gets a new round.
    private void RetryPendingCheckpoint()
    {
        lock (_checkpointLock)
        {
            if (!_disposed && _checkpointRound is null && _checkpointCompleted < _checkpointRequested)
            {
                StartCheckpointRoundLocked();
            }
        }
    }

    // One round: the delay, then tries until a complete checkpoint covers every request counted so far, the tries run out
    // (a Warning; still pending), the database is read-only or the database stops. Never throws.
    private async Task RunCheckpointRoundAsync(TaskCompletionSource<bool> round)
    {
        var outcome = false;
        try
        {
            outcome = await CheckpointRoundAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A checkpoint of {File} failed; it stays pending, and the next write or the daily maintenance tries again", FilePath);
            lock (_checkpointLock)
            {
                _checkpointRound = null;
            }
        }
        finally
        {
            round.TrySetResult(outcome);
        }
    }

    private async Task<bool> CheckpointRoundAsync()
    {
        var started = Stopwatch.GetTimestamp();
        var tries = 0;
        var delay = CheckpointDelay;
        while (true)
        {
            if (!await CheckpointDelayAsync(delay).ConfigureAwait(false))
            {
                return EndCheckpointRound();
            }

            long covers;
            lock (_checkpointLock)
            {
                covers = _checkpointRequested;
            }

            var outcome = TryCheckpoint();
            CheckpointTryHook?.Invoke("tried");
            tries++;
            lock (_checkpointLock)
            {
                _lastCheckpointTryUtc = UtcNow();
                _lastCheckpointOutcome = outcome.ToString();
                if (outcome == CheckpointOutcome.Complete)
                {
                    _lastCheckpointUtc = _lastCheckpointTryUtc;
                    _checkpointCompleted = Math.Max(_checkpointCompleted, covers);
                    if (_checkpointCompleted >= _checkpointRequested)
                    {
                        _checkpointRound = null;
                        return true;
                    }
                }
            }

            switch (outcome)
            {
                case CheckpointOutcome.Complete:
                    // Requests counted while it ran: one more, after the delay.
                    tries = 0;
                    delay = CheckpointDelay;
                    continue;
                case CheckpointOutcome.ReadOnly:
                case CheckpointOutcome.Stopped:
                    _logger.LogDebug("Did not checkpoint {File}: {Outcome}; it stays pending", FilePath, outcome);
                    return EndCheckpointRound();
            }

            if (tries > CheckpointRetryDelays.Count)
            {
                lock (_checkpointLock)
                {
                    _checkpointRoundsFailed++;
                }

                _logger.LogWarning(
                    "The checkpoint of {File} couldn't finish in {Tries} tries over {Seconds:0} s ({Why}); the earlier versions of the pages written since the last one stay in its -wal, and the checkpoint stays pending: the next write or the daily maintenance tries again",
                    FilePath,
                    tries,
                    Stopwatch.GetElapsedTime(started).TotalSeconds,
                    outcome switch
                    {
                        CheckpointOutcome.Writer => "writes kept the writer lock",
                        CheckpointOutcome.Readers => "another connection kept reading an older snapshot",
                        _ => "it failed"
                    });
                return EndCheckpointRound();
            }

            delay = CheckpointRetryDelays[tries - 1];
        }
    }

    // The round ends with requests still pending: the next write, the maintenance or another request starts a new one.
    private bool EndCheckpointRound()
    {
        lock (_checkpointLock)
        {
            _checkpointRound = null;
            return _checkpointCompleted >= _checkpointRequested;
        }
    }

    // False when the database stops meanwhile.
    private async Task<bool> CheckpointDelayAsync(TimeSpan delay)
    {
        if (_disposed)
        {
            return false;
        }

        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _checkpointStopToken).ConfigureAwait(false);
            }
            else
            {
                await Task.Yield();
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        return !_disposed;
    }

    // One try: the writer lock taken only if it is free (never waited for), then the checkpoint with no busy wait, so the
    // lock is held only while frames are copied, never while another connection's read is waited for.
    private CheckpointOutcome TryCheckpoint()
    {
        if (_disposed)
        {
            return CheckpointOutcome.Stopped;
        }

        if (TryEnsureOpen() is not { } state || IsReadOnlyStatus(state.Status))
        {
            return CheckpointOutcome.ReadOnly;
        }

        bool entered;
        try
        {
            entered = _writeLock.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            return CheckpointOutcome.Stopped;
        }

        if (!entered)
        {
            return CheckpointOutcome.Writer;
        }

        try
        {
            if (_disposed)
            {
                return CheckpointOutcome.Stopped;
            }

            if (TryEnsureOpen() is not { } now || IsReadOnlyStatus(now.Status))
            {
                return CheckpointOutcome.ReadOnly;
            }

            CheckpointTryHook?.Invoke("locked");
            if (_disposed)
            {
                return CheckpointOutcome.Stopped;
            }

            return CheckpointCore();
        }
        catch (Exception ex) when (IsBindingFailure(ex))
        {
            NoteBindingFailure(ex);
            return CheckpointOutcome.Failed;
        }
        catch (PluginException ex)
        {
            _logger.LogDebug(ex, "Did not checkpoint {File} just now", FilePath);
            return CheckpointOutcome.Failed;
        }
        finally
        {
            try
            {
                _writeLock.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    // Under the writer lock (TryCheckpoint): TRUNCATE with busy_timeout 0, so a reader of an older snapshot makes it stop
    // at once (busy, the frames it could copy copied) instead of being waited for. The next open of a pooled connection
    // sets busy_timeout again (OpenPragmas); this one sets it back itself.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private CheckpointOutcome CheckpointCore()
    {
        EnterShared();
        try
        {
            using var connection = OpenConnection(PooledConnectionString(), WritablePragmas);
            Execute(connection, null, "PRAGMA busy_timeout=0;");
            try
            {
                using var command = CreateCommand(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
                using var reader = command.ExecuteReader();
                var complete = reader.Read() && reader.GetInt64(0) == 0;
                if (!complete)
                {
                    _logger.LogDebug("The checkpoint of {File} didn't finish: another connection was reading an older snapshot", FilePath);
                }

                return complete ? CheckpointOutcome.Complete : CheckpointOutcome.Readers;
            }
            finally
            {
                Execute(connection, null, "PRAGMA busy_timeout=5000;");
            }
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            MarkCorrupt(DescribeSqliteError(ex), ex);
            return CheckpointOutcome.ReadOnly;
        }
        catch (SqliteException ex) when (IsBusy(ex))
        {
            return CheckpointOutcome.Readers;
        }
        catch (SqliteException ex)
        {
            _logger.LogDebug("Could not checkpoint {File} just now ({Error})", FilePath, DescribeSqliteError(ex));
            return CheckpointOutcome.Failed;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }
}
