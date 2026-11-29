using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Integration;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Lifecycle;

/// <summary>
/// The move journal: the hosted service's loop, the catch-up and the journal's moves.
/// </summary>
internal sealed partial class RatingsLibraryConsumer
{
    /// <summary>
    /// Asks for a move-journal catch-up without waiting (the hook's target). Requests made while one runs are merged into
    /// the next.
    /// </summary>
    public void RequestCatchUp() => _catchUpRequests.Writer.TryWrite(true);

    /// <summary>
    /// Applies the move-journal lines after the stored position and stores the new position, in one transaction.
    /// </summary>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>What was done, for Diagnostics; nothing while the data is read-only.</returns>
    public async Task<IDictionary<string, object?>> CatchUpAsync(CancellationToken cancellationToken)
    {
        var started = Now();
        if (_store.IsReadOnly)
        {
            return RememberCatchUp(Pass("CatchUp", started, "ReadOnly"));
        }

        await _catchUpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var journal = _moves.Read();
            var storedId = ParseJournalId(_store.GetMeta(MoveJournalIdKey));
            var storedSeq = ParseSeq(_store.GetMeta(LastMoveSeqKey)) ?? 0;
            var planned = MoveJournalReader.CatchUp(journal, storedId, storedSeq);
            var result = Pass("CatchUp", started, null);
            result["JournalStatus"] = journal.Status.ToString();
            if (!planned.HasChanges(storedId, storedSeq))
            {
                return RememberCatchUp(result);
            }

            var outcome = await _store.WriteAsync(w => ApplyJournal(w, journal, Now()), cancellationToken).ConfigureAwait(false);
            if (outcome.Reset is not MoveJournalReset.None)
            {
                Logger.LogInformation("The move journal was replayed from the start ({Reset})", outcome.Reset);
            }

            LogMoves(outcome, "Move journal", summarize: false);
            if (outcome.Moved.Count + outcome.ContainersMoved > 0)
            {
                Logger.LogInformation(
                    "Move journal: {Relinked} ratings followed their moved items and {Containers} their moved series or seasons ({Lines} lines, up to {Seq})",
                    outcome.Moved.Count,
                    outcome.ContainersMoved,
                    outcome.Lines,
                    outcome.LastMoveSeq);
            }
            else
            {
                Logger.LogDebug("Move journal: {Lines} new lines, no rating on them (up to {Seq})", outcome.Lines, outcome.LastMoveSeq);
            }

            await NoteAmbiguousAsync(outcome.NewAmbiguous, cancellationToken).ConfigureAwait(false);
            result["Lines"] = outcome.Lines;
            result["Relinked"] = outcome.Moved.Count;
            result["Containers"] = outcome.ContainersMoved;
            result["Ambiguous"] = outcome.NewAmbiguous;
            result["LastMoveSeq"] = outcome.LastMoveSeq;
            return RememberCatchUp(result);
        }
        finally
        {
            _catchUpLock.Release();
        }
    }

    /// <inheritdoc />
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        ItemMovedHookV1.Attach(_hook);
        try
        {
            // The ratings that moved while the server (or User Ratings) was off follow their items first (a catch-up does
            // nothing while the data is read-only; the next hook call or start tries again).
            await CatchUpAsync(stoppingToken).ConfigureAwait(false);

            // Then the detached ratings once: an item back while the server was off takes its ratings now,
            // not at the next 03:20.
            var resolved = await ResolveAtStartupAsync(stoppingToken).ConfigureAwait(false);
            lock (_statusLock)
            {
                _startupResolve = resolved;
                _startupDone = true;
            }

            while (await _catchUpRequests.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                while (_catchUpRequests.Reader.TryRead(out _))
                {
                    // Every request waiting is answered by the one catch-up below.
                }

                await CatchUpAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ItemMovedHookV1.Detach(_hook);
        }
    }

    private static Guid? ParseJournalId(string? text) => Guid.TryParse(text, out var id) ? id : null;

    private static long? ParseSeq(string? text) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq) ? seq : null;

    // Moves the ratings the lines concern: a line moves a rating still on its OldId when the rating was attached
    // before the line, or when an earlier line of this catch-up moved it there; a series or season line moves container ids.
    private static List<(RatingRecord Row, IdentitySnapshot Identity, DateTime? MovedUtc)> ApplyMoves(IReadOnlyList<RatingRecord> rows, IReadOnlyList<MoveJournalLine> lines)
    {
        var current = rows.Select(r => (Row: r, Identity: r.Identity, MovedUtc: (DateTime?)null)).ToList();
        foreach (var line in lines)
        {
            for (var i = 0; i < current.Count; i++)
            {
                var (row, identity, movedUtc) = current[i];
                if (movedUtc is null && line.Utc <= row.AttachedSinceUtc)
                {
                    continue;
                }

                var moved = ItemIdentity.ApplyMove(identity, line);
                if (!ReferenceEquals(moved, identity))
                {
                    current[i] = (row, moved, identity.ItemId == line.OldId ? line.Utc : movedUtc);
                }
            }
        }

        return current.Where(c => !ReferenceEquals(c.Identity, c.Row.Identity)).ToList();
    }

    private IDictionary<string, object?> RememberCatchUp(IDictionary<string, object?> result)
    {
        lock (_statusLock)
        {
            _lastCatchUp = result;
        }

        return result;
    }

    // The catch-up's transaction: the stored position read again under the writer, the lines applied to the attached and
    // detached ratings still on their old ids (under the conflict rule), the new position stored.
    private JournalOutcome ApplyJournal(IRatingsWriter writer, MoveJournal journal, DateTime now)
    {
        var storedId = ParseJournalId(writer.GetMeta(MoveJournalIdKey));
        var storedSeq = ParseSeq(writer.GetMeta(LastMoveSeqKey)) ?? 0;
        var applied = MoveJournalReader.CatchUp(journal, storedId, storedSeq);
        var outcome = new JournalOutcome { Reset = applied.Reset, Lines = applied.Lines.Count, LastMoveSeq = applied.LastMoveSeq };
        if (!applied.HasChanges(storedId, storedSeq))
        {
            return outcome;
        }

        if (applied.Lines.Count > 0)
        {
            var rows = writer.GetOn(applied.Lines.Select(l => l.OldId).Distinct().ToList(), includeDetached: true);
            foreach (var (row, identity, movedUtc) in ApplyMoves(rows, applied.Lines))
            {
                // The row as it is now, inside this transaction (an earlier move of this catch-up may have detached it).
                if (writer.Get(row.Id) is not { } current)
                {
                    continue;
                }

                if (identity.ItemId != current.ItemId && movedUtc is { } utc)
                {
                    var from = current.ItemId;
                    if (Attach(writer, current, identity.ItemId, identity, utc, now, outcome))
                    {
                        outcome.Moved.Add((current.Id, from, identity.ItemId, nameof(MatchStrength.Exact), nameof(MatchSource.Journal)));
                    }
                }
                else
                {
                    writer.Upsert(current with { Identity = Normalize(identity with { ItemId = current.ItemId }) });
                    outcome.ContainersMoved++;
                }
            }
        }

        if (applied.JournalId is { } journalId)
        {
            writer.SetMeta(MoveJournalIdKey, journalId.ToString("N", CultureInfo.InvariantCulture));
        }

        writer.SetMeta(LastMoveSeqKey, applied.LastMoveSeq.ToString(CultureInfo.InvariantCulture));
        return Ambiguous(writer, outcome, now);
    }

    private sealed class JournalOutcome : WriteOutcome
    {
        public MoveJournalReset Reset { get; init; }

        public int Lines { get; init; }

        public long LastMoveSeq { get; init; }

        public int ContainersMoved { get; set; }
    }
}
