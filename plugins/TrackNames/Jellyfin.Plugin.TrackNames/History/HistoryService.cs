using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Overrides;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// The history for the API (<see cref="ITrackNamesHistory"/>): pages of <see cref="AuditLog"/>, and Undo, which goes
/// the way the change went: a name in Jellyfin through <see cref="TrackNamesService"/> (the applier, under the item's
/// lock), a "Not a commentary" through <see cref="CandidatesService"/>.
/// </summary>
internal sealed class HistoryService : ITrackNamesHistory, IDisposable
{
    private readonly AuditLog _history;
    private readonly TrackNamesService _names;
    private readonly CandidatesService _candidates;
    private readonly ILogger<HistoryService> _logger;
    private readonly SemaphoreSlim _undoGate = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryService"/> class.
    /// </summary>
    /// <param name="history">The audit log.</param>
    /// <param name="names">The names kept in Jellyfin.</param>
    /// <param name="candidates">The Candidates list.</param>
    /// <param name="logger">The logger.</param>
    public HistoryService(AuditLog history, TrackNamesService names, CandidatesService candidates, ILogger<HistoryService> logger)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(logger);
        _history = history;
        _names = names;
        _candidates = candidates;
        _logger = logger;
    }

    /// <inheritdoc />
    public TrackNamesHistoryDto GetPage(int? startIndex, int? limit, Guid? itemId)
    {
        var (start, take) = CandidatesService.Page(startIndex, limit);
        var entries = _history.Current().Entries;
        var chosen = itemId is { } id ? entries.Where(e => e.ItemId == id).ToList() : entries;
        return new TrackNamesHistoryDto
        {
            Items = NewestFirst(chosen).Skip(start).Take(take).Select(ToDto).ToList(),
            TotalRecordCount = chosen.Count,
            StartIndex = start
        };
    }

    /// <inheritdoc />
    public async Task<TrackNamesHistoryEntryDto> UndoAsync(Guid entryId, Guid? undoneBy, CancellationToken cancellationToken)
    {
        // One undo at a time, from reading the entry to recording the undo: two administrators undoing the same entry get
        // AlreadyUndone the second time, not a refusal about the change the first undo made.
        await _undoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await UndoOneAsync(entryId, undoneBy, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _undoGate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _undoGate.Dispose();

    /// <summary>
    /// Orders entries newest first: by <see cref="HistoryEntry.ChangedUtc"/>, then the later written first (the log keeps
    /// them in the order they were written).
    /// </summary>
    /// <param name="entries">The entries, in the log's order.</param>
    /// <returns>The entries, newest first.</returns>
    internal static IEnumerable<HistoryEntry> NewestFirst(IReadOnlyList<HistoryEntry> entries)
        => entries.Select((entry, index) => (entry, index))
            .OrderByDescending(x => x.entry.ChangedUtc)
            .ThenByDescending(x => x.index)
            .Select(x => x.entry);

    private async Task<TrackNamesHistoryEntryDto> UndoOneAsync(Guid entryId, Guid? undoneBy, CancellationToken cancellationToken)
    {
        var entry = _history.Find(entryId) ?? throw PluginException.NotFound("There is no history entry with that id.");
        if (entry.UndoneBy is not null)
        {
            throw UndoRefusals.Refuse(UndoRefusals.AlreadyUndone, "That change was undone already.");
        }

        HistoryEntry undo;
        if (string.Equals(entry.Kind, HistoryKinds.Dismiss, StringComparison.Ordinal) && entry.Undoable)
        {
            undo = await _candidates.UndoDismissalAsync(entry, undoneBy, cancellationToken).ConfigureAwait(false);
        }
        else if (!entry.Undoable)
        {
            throw UndoRefusals.Refuse(UndoRefusals.NotUndoable, NotUndoable(entry));
        }
        else if (string.Equals(entry.Where, HistoryWhere.File, StringComparison.Ordinal))
        {
            // A write into the file is undone by a file job, which records the undo itself (with the write).
            var fileJobs = _names.FileJobs ?? throw UndoRefusals.Refuse(UndoRefusals.FileNotAvailable, "Undoing a change written into the file isn't available.");
            return ToDto(await fileJobs.UndoAsync(entry, undoneBy, cancellationToken).ConfigureAwait(false));
        }
        else if (!string.Equals(entry.Where, HistoryWhere.Jellyfin, StringComparison.Ordinal))
        {
            throw UndoRefusals.Refuse(UndoRefusals.FileNotAvailable, "Undoing that change isn't available.");
        }
        else
        {
            undo = await _names.UndoAsync(entry, undoneBy, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await _history.UpdateAsync(d => d.Append([undo]).MarkUndone(entry.Id, undo.Id), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The change itself was made; only its record is missing.
            _logger.LogWarning(ex, "Track Names undid history entry {EntryId} but couldn't record the undo", entry.Id.ToString("N", CultureInfo.InvariantCulture));
        }

        return ToDto(undo);
    }

    /// <summary>
    /// Gets an entry as the API sends it.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The DTO.</returns>
    internal static TrackNamesHistoryEntryDto ToDto(HistoryEntry entry) => new()
    {
        Id = entry.Id,
        ChangedUtc = entry.ChangedUtc,
        ChangedBy = entry.ChangedBy,
        Source = entry.Source,
        Kind = entry.Kind,
        Where = entry.Where,
        ItemId = entry.ItemId,
        ItemName = entry.ItemName,
        VersionName = entry.VersionName,
        Path = entry.Path,
        AudioPosition = entry.AudioPosition,
        OldName = entry.OldName,
        NewName = entry.NewName,
        NameKind = entry.After?.Kind ?? entry.FileWrite?.Kind,
        Detail = entry.Detail,
        UndoOf = entry.UndoOf,
        UndoneBy = entry.UndoneBy,
        Undoable = entry.Undoable
    };

    private static string NotUndoable(HistoryEntry entry)
        => entry.Kind switch
        {
            HistoryKinds.Restored or HistoryKinds.RestoreFailed or HistoryKinds.BackupDiscarded => "This line says a write into the file failed and what was done about it; there is nothing to undo.",
            HistoryKinds.Undismiss => "Taking back \"Not a commentary\" can't be undone: the next scan lists the item again, and it can be marked then.",
            _ when string.Equals(entry.Source, HistorySources.System, StringComparison.Ordinal)
                => "Track Names made this change itself, because the file changed; rename or reset the track instead.",
            _ => "That change can't be undone."
        };
}
