using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmartSearch.AutoCollections;

/// <summary>
/// The dynamic collections' run state, <c>data/smartsearch/auto-collections-state.json</c>, through the kit's JSON store.
/// </summary>
/// <remarks>
/// <para><b>Starts empty when unreadable.</b> Every run compares with the live collection, but the state also holds what
/// a run can't rebuild: the edits made in the server's collection editor that no run has sorted yet, the guard's baseline
/// (the last run's candidate count and query), a held removal and its approval, and whether the default poster was given.
/// Where the kit would keep an unreadable file read-only until an administrator decides (no <c>.bak</c>, no snapshot), this
/// store starts empty at once, the unreadable file kept aside by the kit, so the collections keep updating. What is lost
/// is made safe by the guard: a run without a baseline holds every removal for a review (<see cref="GuardReasons.NoBaseline"/>).
/// Edits not yet sorted are lost: an item removed by hand comes back with the next run, and one added by hand waits in
/// that review. The state has no snapshots of its own. A file that is missing while definitions have collections was
/// lost in the same way, and is warned about once at startup (<see cref="WarnIfLost"/>).</para>
/// <para>A file of a newer schema version stays read-only, as the kit leaves it: the state is then kept in memory only,
/// so the tab still shows each run, and the newer file is left for the newer version.</para>
/// </remarks>
internal sealed class AutoCollectionStateStore : IDisposable
{
    /// <summary>The store's file name.</summary>
    public const string FileName = "auto-collections-state.json";

    private readonly ILogger _logger;
    private readonly SemaphoreSlim _recovery = new(1, 1);
    private readonly Lock _memoryLock = new();
    private AutoCollectionsStateDocument? _memory;
    private int _readOnlyLogged;
    private int _lostChecked;

    /// <summary>
    /// Initializes a new instance of the <see cref="AutoCollectionStateStore"/> class.
    /// </summary>
    /// <param name="file">The store file.</param>
    /// <param name="logger">The store's logger.</param>
    /// <param name="timeProvider">The clock; the system clock by default.</param>
    public AutoCollectionStateStore(string file, ILogger logger, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        Documents = CreateStore(file, logger, timeProvider);
    }

    /// <summary>Gets the kit store.</summary>
    public JsonDocumentStore<AutoCollectionsStateDocument> Documents { get; }

    /// <summary>Gets the current state document: the file's, or the one kept in memory while the file is read-only.</summary>
    public AutoCollectionsStateDocument Current
    {
        get
        {
            lock (_memoryLock)
            {
                return _memory ?? Documents.Current;
            }
        }
    }

    /// <summary>Creates the kit store: schema version 1, no migrations, the kit's format.</summary>
    /// <param name="file">The file.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <returns>The store.</returns>
    public static JsonDocumentStore<AutoCollectionsStateDocument> CreateStore(string file, ILogger logger, TimeProvider? timeProvider = null)
        => new(file, AutoCollectionsStateDocument.CurrentVersion, AutoCollectionsStateDocument.CreateEmpty, [], logger, JsonStoreFormat.Options, timeProvider);

    /// <summary>Gets a definition's state.</summary>
    /// <param name="definitionId">The definition's id.</param>
    /// <returns>The state, or <c>null</c> when it never ran.</returns>
    public AutoCollectionState? Find(Guid definitionId) => Current.States.TryGetValue(definitionId, out var state) ? state : null;

    /// <summary>
    /// Loads the file, starting empty when the kit found it unreadable (see the class). Called before every change; cheap
    /// once loaded.
    /// </summary>
    /// <param name="cancellationToken">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public async Task EnsureUsableAsync(CancellationToken cancellationToken)
    {
        if (!Documents.CanRecover)
        {
            return;
        }

        await _recovery.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Documents.CanRecover)
            {
                _logger.LogWarning("The dynamic collections' run state ({Status}) can't be read; it starts empty. Edits made by hand that no run had sorted yet and held removals are lost, and the next run of each dynamic collection holds its removals for a review", Documents.Status);
                await Documents.RecoverAsync(null, startEmpty: true, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _recovery.Release();
        }
    }

    /// <summary>
    /// Warns, once, when the file is missing (and had no <c>.bak</c> to take its place) while dynamic collections already
    /// have a collection: their run state was there and is gone, and it starts empty. A first start has no collection yet,
    /// and an imported definition comes without one, so neither is warned about.
    /// </summary>
    /// <param name="definitions">The definitions.</param>
    public void WarnIfLost(IEnumerable<AutoCollectionDefinition?> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        if (Interlocked.Exchange(ref _lostChecked, 1) != 0
            || Documents.Status != StoreStatus.Ok
            || File.Exists(Documents.FilePath)
            || Current.States is { Count: > 0 })
        {
            return;
        }

        var bound = definitions.Count(d => d?.CollectionId is not null);
        if (bound > 0)
        {
            _logger.LogWarning("The dynamic collections' run state file is missing, although {Count} dynamic collections have a collection; it starts empty. Edits made by hand that no run had sorted yet and held removals are lost, and the next run of each dynamic collection holds its removals for a review", bound);
        }
    }

    /// <summary>Changes one definition's state (the file's, or the memory's while the file is read-only).</summary>
    /// <param name="definitionId">The definition's id.</param>
    /// <param name="change">The change, given the current state or <c>null</c>.</param>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>The state after the change.</returns>
    public async Task<AutoCollectionState> UpdateAsync(Guid definitionId, Func<AutoCollectionState?, AutoCollectionState> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        AutoCollectionState? result = null;
        AutoCollectionsStateDocument Apply(AutoCollectionsStateDocument document)
        {
            var states = new Dictionary<Guid, AutoCollectionState>(document.States ?? new Dictionary<Guid, AutoCollectionState>());
            states.TryGetValue(definitionId, out var current);
            result = change(current);
            if (ReferenceEquals(result, current))
            {
                return document;
            }

            states[definitionId] = result;
            return document with { States = states };
        }

        await EnsureUsableAsync(cancellationToken).ConfigureAwait(false);
        if (!Documents.IsReadOnly)
        {
            await Documents.UpdateAsync(Apply, cancellationToken).ConfigureAwait(false);
            return result!;
        }

        if (Interlocked.Exchange(ref _readOnlyLogged, 1) == 0)
        {
            _logger.LogWarning("The dynamic collections' run state file is read-only ({Status}); the state is kept in memory until a restart", Documents.Status);
        }

        lock (_memoryLock)
        {
            _memory = Apply(_memory ?? Documents.Current);
        }

        return result!;
    }

    /// <summary>Drops the states of definitions that no longer exist.</summary>
    /// <param name="definitionIds">The ids of the definitions that exist.</param>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>The number of states dropped.</returns>
    public async Task<int> PruneAsync(IReadOnlyCollection<Guid> definitionIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definitionIds);
        var keep = definitionIds.ToHashSet();
        var dropped = 0;
        AutoCollectionsStateDocument Apply(AutoCollectionsStateDocument document)
        {
            var states = (document.States ?? new Dictionary<Guid, AutoCollectionState>()).Where(p => keep.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
            dropped = (document.States?.Count ?? 0) - states.Count;
            return dropped == 0 ? document : document with { States = states };
        }

        await EnsureUsableAsync(cancellationToken).ConfigureAwait(false);
        if (!Documents.IsReadOnly)
        {
            await Documents.UpdateAsync(Apply, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            lock (_memoryLock)
            {
                _memory = Apply(_memory ?? Documents.Current);
            }
        }

        return dropped;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Documents.Dispose();
        _recovery.Dispose();
    }
}
