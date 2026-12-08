using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.TrackNames.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// <c>data/tracknames/history.json</c> through the kit's JSON store: the audit log behind the History tab and Undo.
/// Every rename, reset and dismissal, and every name Track Names itself stopped putting back, is one entry; entries
/// older than <see cref="KeepDays"/> days are pruned by the daily task.
/// </summary>
/// <remarks>
/// <para>Writes go through one queue (<see cref="StoreQueue{TDoc}"/>), so a library refresh that marks many names stale
/// costs a few writes. <see cref="Record"/> never throws: the change it records was already made, and a log that can't
/// be written must not undo it or fail Jellyfin's save; the failure is logged.</para>
/// <para>A file the store can't read leaves it read-only, never emptied: the History API answers 503 and nothing is
/// recorded until it can be read.</para>
/// </remarks>
internal sealed class AuditLog
{
    /// <summary>The store's file name in the data folder.</summary>
    public const string FileName = "history.json";

    /// <summary>How long an entry is kept: 365 days.</summary>
    public const int KeepDays = 365;

    private readonly ILogger _logger;
    private readonly StoreQueue<HistoryDocument> _queue;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuditLog"/> class.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="logger">The store's logger.</param>
    /// <param name="time">The clock.</param>
    public AuditLog(string file, ILogger logger, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        Time = time ?? TimeProvider.System;
        Documents = CreateStore(file, logger, Time);
        _queue = new StoreQueue<HistoryDocument>(Documents.UpdateAsync, logger, "its history");
    }

    /// <summary>Gets the kit store.</summary>
    public JsonDocumentStore<HistoryDocument> Documents { get; }

    /// <summary>Gets the clock.</summary>
    public TimeProvider Time { get; }

    /// <summary>Gets how many times the queue went to the store.</summary>
    internal long Batches => _queue.Batches;

    /// <summary>
    /// Creates the kit store: schema version 1, no migrations, the kit's format.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    /// <param name="recoveryPage">Whether the messages send an admin to a recovery page; only the kit's conformance
    /// suite asks for it.</param>
    /// <returns>The store.</returns>
    public static JsonDocumentStore<HistoryDocument> CreateStore(string file, ILogger logger, TimeProvider? time = null, bool recoveryPage = false)
        => new(file, HistoryDocument.CurrentVersion, HistoryDocument.CreateEmpty, [], logger, JsonStoreFormat.Options, time, recoveryPage: recoveryPage);

    /// <summary>
    /// Records entries, after every change queued before; an entry whose id is in the history already is left out, so
    /// recording one again changes nothing. Never throws: a failure is logged.
    /// </summary>
    /// <param name="entries">The entries.</param>
    /// <returns>A task that ends with whether they were written; it never faults.</returns>
    public Task<bool> Record(IReadOnlyCollection<HistoryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return Task.FromResult(true);
        }

        var list = entries.ToList();
        return _queue.Enqueue(d => d.Append(list.Where(e => d.Entries.All(x => x.Id != e.Id)).ToList()), list.Count == 1 ? "a " + list[0].Kind : list.Count + " changes");
    }

    /// <summary>
    /// Records an entry that takes back an earlier one, after every change queued before: the latest entry
    /// <paramref name="undoes"/> matches that isn't undone yet is marked undone by it, and the entry's
    /// <see cref="HistoryEntry.UndoOf"/> names it. With no such entry it is recorded alone. Never throws.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="undoes">Which earlier entry it takes back.</param>
    /// <returns>A task that ends with whether it was written; it never faults.</returns>
    public Task<bool> RecordUndo(HistoryEntry entry, Func<HistoryEntry, bool> undoes)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(undoes);
        return _queue.Enqueue(
            d =>
            {
                var original = d.Entries.LastOrDefault(e => e.UndoneBy is null && e.Id != entry.Id && undoes(e));
                return original is null
                    ? d.Append([entry])
                    : d.Append([entry with { UndoOf = original.Id }]).MarkUndone(original.Id, entry.Id);
            },
            "a " + entry.Kind);
    }

    /// <summary>
    /// Changes the document after every change queued before, and waits for it to be written.
    /// </summary>
    /// <param name="change">The change.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The document after the change.</returns>
    /// <exception cref="Kit.Api.PluginException">503: the store is read-only or the write failed.</exception>
    public Task<HistoryDocument> UpdateAsync(Func<HistoryDocument, HistoryDocument> change, CancellationToken cancellationToken)
        => _queue.UpdateAsync(change, cancellationToken);

    /// <summary>
    /// Gets a task that ends when every change queued so far was written or failed.
    /// </summary>
    /// <returns>The task; it never faults.</returns>
    public Task FlushAsync() => _queue.FlushAsync();

    /// <summary>
    /// Gets the document; throws the store's 503 while it can't be read.
    /// </summary>
    /// <returns>The document.</returns>
    /// <exception cref="Kit.Api.PluginException">503: the store is read-only or can't be read.</exception>
    public HistoryDocument Current()
    {
        Documents.ThrowIfReadOnly();
        return Documents.Current;
    }

    /// <summary>
    /// Gets an entry.
    /// </summary>
    /// <param name="entryId">The entry's id.</param>
    /// <returns>The entry, or null.</returns>
    /// <exception cref="Kit.Api.PluginException">503: the store is read-only or can't be read.</exception>
    public HistoryEntry? Find(Guid entryId) => Current().Entries.FirstOrDefault(e => e.Id == entryId);

    /// <summary>
    /// Removes the entries older than <see cref="KeepDays"/> days. Never throws: a failure is logged.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>How many were removed; -1 when the log couldn't be changed.</returns>
    public async Task<int> PruneAsync(CancellationToken cancellationToken)
    {
        var cutoff = Time.GetUtcNow().UtcDateTime.AddDays(-KeepDays);
        var removed = 0;
        try
        {
            await _queue.UpdateAsync(
                d =>
                {
                    var kept = d.Entries.Where(e => e.ChangedUtc >= cutoff).ToList();
                    removed = d.Entries.Count - kept.Count;
                    return removed == 0 ? d : d with { Entries = kept };
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Track Names couldn't remove its history entries older than {Days} days", KeepDays);
            return -1;
        }

        if (removed > 0)
        {
            _logger.LogInformation("Track Names removed {Count} history entries older than {Days} days", removed, KeepDays);
        }

        return removed;
    }

    /// <summary>
    /// Gets the Diagnostics entry: the store's status and how many entries it holds.
    /// </summary>
    /// <returns>The entry.</returns>
    public IDictionary<string, object?> Describe()
    {
        var entry = new Dictionary<string, object?>();
        try
        {
            entry["Store"] = Documents.Status.ToString();
            if (Documents.IsReadOnly)
            {
                entry["StoreMessage"] = Documents.StatusMessage;
            }
            else
            {
                var document = Documents.Current;
                entry["Entries"] = document.Entries.Count;
                entry["Oldest"] = document.Entries.Count > 0 ? document.Entries.Min(e => e.ChangedUtc) : null;
            }
        }
        catch (Exception ex)
        {
            entry["Store"] = "Unavailable";
            entry["StoreMessage"] = ex.Message;
        }

        return entry;
    }
}
