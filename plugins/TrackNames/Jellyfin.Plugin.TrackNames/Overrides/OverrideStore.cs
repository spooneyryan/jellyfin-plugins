using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.TrackNames.Storage;
using Jellyfin.Plugin.TrackNames.Tracks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// <c>data/tracknames/overrides.json</c> through the kit's JSON store: the names kept in Jellyfin. It also answers the
/// file's own title of a track that shows a kept name (<see cref="IFileTitleSource"/>).
/// </summary>
/// <remarks>
/// <para>Reads are the store's document in memory, loaded once (<see cref="TryGetCurrent"/>): the stream-saving step
/// asks on every save and never reads the disk for it. A file the store can't load is tried again at most every
/// <see cref="RetryAfterFailure"/>, so a locked file doesn't cost a disk access per save.</para>
/// <para>Every change runs through one queue (<see cref="StoreQueue{TDoc}"/>), in order, and every change already waiting
/// when a write starts goes into that one write: a library refresh that re-reads many files with kept names costs a few
/// writes, not one each. <see cref="Enqueue"/> is for the stream-saving step and the
/// library's events: the change is written on a pool thread and a failure is logged, never thrown.
/// <see cref="UpdateAsync"/> is for the API: the caller waits and gets the failure. A change is a function of the
/// document as it is when it runs, so changes decided against an earlier document check what they change
/// (<see cref="OverrideRules.Commit"/>).</para>
/// <para>Nothing else holds the names, so the store keeps the kit's rule: a file it can't read (and no readable
/// <c>.bak</c>) leaves it read-only, never empty; no name is then put back, and nothing is changed.</para>
/// </remarks>
internal sealed class OverrideStore : IFileTitleSource
{
    /// <summary>The store's file name in the data folder.</summary>
    public const string FileName = "overrides.json";

    /// <summary>How long after a failed load the next read tries again.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly StoreQueue<OverridesDocument> _queue;
    private long _failedLoadAt = long.MinValue;
    private FileIndex? _fileIndex;

    /// <summary>
    /// Initializes a new instance of the <see cref="OverrideStore"/> class.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="logger">The store's logger.</param>
    /// <param name="time">The clock.</param>
    public OverrideStore(string file, ILogger logger, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _time = time ?? TimeProvider.System;
        Documents = CreateStore(file, logger, _time);
        _queue = new StoreQueue<OverridesDocument>(Documents.UpdateAsync, logger, "its kept track names");
    }

    /// <summary>Gets the kit store.</summary>
    public JsonDocumentStore<OverridesDocument> Documents { get; }

    /// <summary>Gets the clock.</summary>
    public TimeProvider Time => _time;

    /// <summary>Gets how many times the queue went to the store: once for every change waiting then, however many.</summary>
    internal long Batches => _queue.Batches;

    /// <summary>
    /// Creates the kit store: schema version 1, no migrations, the kit's format.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    /// <param name="recoveryPage">Whether the messages send an admin to a recovery page; only the kit's conformance
    /// suite, whose messages assume one, asks for it.</param>
    /// <returns>The store.</returns>
    public static JsonDocumentStore<OverridesDocument> CreateStore(string file, ILogger logger, TimeProvider? time = null, bool recoveryPage = false)
        => new(file, OverridesDocument.CurrentVersion, OverridesDocument.CreateEmpty, [], logger, JsonStoreFormat.Options, time, recoveryPage: recoveryPage);

    /// <summary>
    /// Gets the document in memory, loading it the first time; never throws. A load that failed is tried again only
    /// after <see cref="RetryAfterFailure"/>.
    /// </summary>
    /// <param name="document">The document; the empty one when it can't be had.</param>
    /// <returns>Whether the document could be had (a read-only store's counts too: it is served, never written).</returns>
    public bool TryGetCurrent(out OverridesDocument document)
    {
        var failedAt = Interlocked.Read(ref _failedLoadAt);
        if (failedAt != long.MinValue && _time.GetElapsedTime(failedAt) < RetryAfterFailure)
        {
            document = OverridesDocument.CreateEmpty();
            return false;
        }

        try
        {
            document = Documents.Current;
            Interlocked.Exchange(ref _failedLoadAt, long.MinValue);
            return true;
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _failedLoadAt, _time.GetTimestamp()) == long.MinValue)
            {
                _logger.LogWarning(ex, "Track Names couldn't read {File}; no kept track name is put back until it can", FileName);
            }

            document = OverridesDocument.CreateEmpty();
            return false;
        }
    }

    /// <summary>
    /// Gets an item's record from the document in memory; never throws.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The record, or null.</returns>
    public OverrideItemRecord? Find(Guid itemId)
        => TryGetCurrent(out var document) && document.Items.TryGetValue(itemId, out var record) ? record : null;

    /// <summary>
    /// Gets the records whose file has a size and a last-write time (to the second): the records a moved file may have
    /// come from. From an index of the document in memory, built once per document.
    /// </summary>
    /// <param name="file">The file now.</param>
    /// <returns>The records, by item.</returns>
    public IReadOnlyList<KeyValuePair<Guid, OverrideItemRecord>> FindByFile(FileIdentity? file)
    {
        if (file is not { Size: { } size, LastWriteUtc: { } written } || !TryGetCurrent(out var document) || document.Items.Count == 0)
        {
            return [];
        }

        var index = _fileIndex;
        if (index is null || !ReferenceEquals(index.Document, document))
        {
            index = new FileIndex(document);
            _fileIndex = index;
        }

        return index.Find(size, written);
    }

    /// <inheritdoc />
    public bool TryGetFileTitle(Guid itemId, int audioPosition, string? storedTitle, out string? fileTitle)
    {
        var track = Find(itemId)?.Track(audioPosition);
        if (track is not null && string.Equals(track.Name, storedTitle, StringComparison.Ordinal))
        {
            fileTitle = track.FileTitle;
            return true;
        }

        fileTitle = null;
        return false;
    }

    /// <summary>
    /// Changes the document after every change queued before, and waits for it to be written.
    /// </summary>
    /// <param name="change">The change, as <see cref="JsonDocumentStore{TDoc}.UpdateAsync"/> takes it.</param>
    /// <param name="cancellationToken">Stops waiting for the change; a write that started finishes.</param>
    /// <returns>The document after the change.</returns>
    /// <exception cref="Kit.Api.PluginException">503: the store is read-only or the write failed.</exception>
    public async Task<OverridesDocument> UpdateAsync(Func<OverridesDocument, OverridesDocument> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        return await _queue.UpdateAsync(change, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Queues a change, written on a pool thread after every change queued before; a failure is logged, never thrown.
    /// </summary>
    /// <param name="change">The change.</param>
    /// <param name="what">What it is, for the log.</param>
    /// <param name="written">Runs once the change is written, before the returned task and <see cref="FlushAsync"/> end;
    /// never when it failed.</param>
    /// <returns>A task that ends with whether the change was written; it never faults.</returns>
    public Task<bool> Enqueue(Func<OverridesDocument, OverridesDocument> change, string what, Action? written = null) => _queue.Enqueue(change, what, written);

    /// <summary>
    /// Gets a task that ends when every change queued so far was written or failed.
    /// </summary>
    /// <returns>The task; it never faults.</returns>
    public Task FlushAsync() => _queue.FlushAsync();

    /// <summary>
    /// Gets the counts for the Diagnostics entry: items, applied and stale names, orphaned items.
    /// </summary>
    /// <returns>The counts, or null when the document can't be had.</returns>
    public (int Items, int Applied, int Stale, int Orphaned)? Counts()
    {
        if (!TryGetCurrent(out var document))
        {
            return null;
        }

        var tracks = document.Items.Values.SelectMany(i => i.Tracks).ToList();
        return (
            document.Items.Count,
            tracks.Count(t => t.State == OverrideState.Applied),
            tracks.Count(t => t.State == OverrideState.Stale),
            document.Items.Values.Count(i => i.OrphanedUtc is not null));
    }

    // The records by file size and last-write time to the second, for a moved file.
    private sealed class FileIndex
    {
        private readonly Dictionary<(long Size, long Seconds), List<KeyValuePair<Guid, OverrideItemRecord>>> _byFile = [];

        public FileIndex(OverridesDocument document)
        {
            Document = document;
            foreach (var pair in document.Items)
            {
                if (pair.Value.File is { Size: { } size, LastWriteUtc: { } written })
                {
                    var key = (size, Seconds(written));
                    if (!_byFile.TryGetValue(key, out var list))
                    {
                        _byFile[key] = list = [];
                    }

                    list.Add(pair);
                }
            }
        }

        public OverridesDocument Document { get; }

        public IReadOnlyList<KeyValuePair<Guid, OverrideItemRecord>> Find(long size, DateTime written)
            => _byFile.TryGetValue((size, Seconds(written)), out var list) ? list : [];

        private static long Seconds(DateTime time)
            => (time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time).Ticks / TimeSpan.TicksPerSecond;
    }
}
