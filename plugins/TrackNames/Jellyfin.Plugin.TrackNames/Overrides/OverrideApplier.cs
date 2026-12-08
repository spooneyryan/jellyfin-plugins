using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// Keeps the names in Jellyfin's stream rows: writes them on a rename, takes them out on a reset, and puts them back
/// whenever Jellyfin reads a file again and writes the file's own titles.
/// </summary>
/// <remarks>
/// <para><b>Where names are put back</b> (spike TR-S1):</para>
/// <list type="bullet">
/// <item><see cref="OnSaving"/>, inside Jellyfin's own save through <see cref="MediaStreamRepositoryDecorator"/>: the
/// file's titles are never stored. The file's identity is one look at its directory entry
/// (<see cref="FileIdentity.FromFileSystem"/>), since the item's own size lags behind during the probe; there is no
/// other disk access, and record changes are queued (<see cref="OverrideStore.Enqueue"/>). When the file changed, the
/// item's run time can't be trusted yet (Jellyfin may hand over another copy of the item than the one the probe fills),
/// so the length is left out of the check there and checked after the save, in <see cref="OnItemUpdated"/>.</item>
/// <item><see cref="OnItemUpdated"/>, the fallback: after the save, when the decorator isn't in place or the stored rows
/// don't show the names. It runs on Jellyfin's refresh thread, which waits for it, so it reads the item's rows once and
/// does nothing more when they show the names.</item>
/// <item><see cref="RunPassAsync"/>: at startup and in the daily task, every record.</item>
/// </list>
/// <para>Never a post-refresh metadata provider: it doesn't run for a locked item, while the probe does.</para>
/// <para>Each rename, reset and re-apply of an item holds the item's lock (<see cref="ItemLocks"/>); Jellyfin's threads
/// wait for it at most <see cref="LockWait"/> and then go on without it.</para>
/// <para><b>Items that go</b>: a record stays, orphaned, for <see cref="OverrideRules.OrphanDays"/> days. An item that
/// comes back with the same id (a drive mounted again) has it again. A new item whose file has the same size and
/// last-write time as a recorded file at another path (Library Maintenance's move) takes the record when every name's
/// track checks the same, unless the recorded file is still there (a copy).</para>
/// </remarks>
internal sealed class OverrideApplier
{
    /// <summary>How long Jellyfin's own threads wait for an item's lock before they go on without it.</summary>
    public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);

    private readonly OverrideStore _store;
    private readonly StreamRows _rows;
    private readonly ItemLocks _locks;
    private readonly DecoratorStatus _decorator;
    private readonly IPluginConfigurationProvider _configuration;
    private readonly Func<ILibraryManager?> _library;
    private readonly ILogger<OverrideApplier> _logger;
    private readonly AuditLog? _history;
    private readonly ConcurrentDictionary<Guid, IReadOnlyDictionary<int, string?>> _verify = new();
    private readonly ConcurrentDictionary<Guid, Guid> _attach = new();
    private readonly ConcurrentDictionary<Guid, byte> _failedItems = new();
    private OverridePassResult? _lastPass;

    /// <summary>
    /// Initializes a new instance of the <see cref="OverrideApplier"/> class.
    /// </summary>
    /// <param name="store">The kept names.</param>
    /// <param name="rows">The stream rows, past the decorator.</param>
    /// <param name="locks">The items' locks.</param>
    /// <param name="decorator">Whether the decorator is in place.</param>
    /// <param name="configuration">The settings (the generic name words).</param>
    /// <param name="library">Gets Jellyfin's library when first needed: it isn't taken at construction, since Jellyfin
    /// builds the library with the stream repository the decorator takes this applier into.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="history">The audit log every change is recorded in; none in some tests.</param>
    public OverrideApplier(
        OverrideStore store,
        StreamRows rows,
        ItemLocks locks,
        DecoratorStatus decorator,
        IPluginConfigurationProvider configuration,
        Func<ILibraryManager?> library,
        ILogger<OverrideApplier> logger,
        AuditLog? history = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(locks);
        ArgumentNullException.ThrowIfNull(decorator);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _rows = rows;
        _locks = locks;
        _decorator = decorator;
        _configuration = configuration;
        _library = library;
        _logger = logger;
        _history = history;
    }

    /// <summary>Gets the kept names.</summary>
    public OverrideStore Store => _store;

    /// <summary>Gets the audit log, when there is one.</summary>
    public AuditLog? History => _history;

    /// <summary>Gets the decorator's status.</summary>
    public DecoratorStatus Decorator => _decorator;

    /// <summary>Gets the last pass's result, for the Diagnostics entry.</summary>
    public OverridePassResult? LastPass => Volatile.Read(ref _lastPass);

    /// <summary>Gets the items whose names the decorator put back on a changed file, to be checked after the save.</summary>
    internal IReadOnlyCollection<Guid> PendingChecks => _verify.Keys.ToList();

    /// <summary>Gets the new items that may take a moved file's record, by the item the record is for.</summary>
    internal IReadOnlyDictionary<Guid, Guid> PendingMoves => new Dictionary<Guid, Guid>(_attach);

    /// <summary>
    /// Takes an item's lock for a save of its streams through the decorator, so the save itself (not only the names put
    /// into it) is one at a time with a rename, a reset or a re-apply of the item: none of them can read the rows before
    /// the save and write them back after it. Waits at most <see cref="LockWait"/>; never throws.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The lock, released when disposed; null when it couldn't be had in time.</returns>
    public IDisposable? EnterSave(Guid itemId)
    {
        try
        {
            var held = _locks.TryLock(itemId, LockWait);
            if (held is null)
            {
                _logger.LogDebug("Track Names: a save of item {ItemId} went on without its lock after {Seconds} s", N(itemId), LockWait.TotalSeconds);
            }

            return held;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Track Names: a save of item {ItemId} went on without its lock", N(itemId));
            return null;
        }
    }

    /// <summary>
    /// Puts the kept names into a list of streams Jellyfin is about to save (the decorator's step, inside
    /// <see cref="EnterSave"/>). Never throws: a failure is logged once per item and the streams are left as they were.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="streams">The streams, with the file's own titles; titles are changed in place.</param>
    public void OnSaving(Guid itemId, IReadOnlyList<MediaStream> streams)
    {
        if (streams is null || !_store.TryGetCurrent(out var document))
        {
            return;
        }

        document.Items.TryGetValue(itemId, out var record);
        Guid from = default;
        if (record is null && (_attach.IsEmpty || !_attach.TryGetValue(itemId, out from)))
        {
            return;
        }

        var before = streams.Select(s => s?.Title).ToArray();
        try
        {
            var written = record is not null ? SaveWithNames(itemId, record, streams) : SaveMoved(itemId, from, streams);
            _decorator.Saved(written > 0);
        }
        catch (Exception ex)
        {
            for (var i = 0; i < streams.Count && i < before.Length; i++)
            {
                if (streams[i] is { } stream)
                {
                    stream.Title = before[i];
                }
            }

            _decorator.Failed();
            Failed(itemId, ex, "while Jellyfin saved its streams; they were saved as the file has them");
        }
    }

    /// <summary>
    /// After Jellyfin saved an item (<c>ILibraryManager.ItemUpdated</c>): checks a name the decorator put back on a
    /// changed file, puts the names back when the rows don't show them (the fallback), and takes a moved file's record
    /// when the decorator isn't in place. Never throws.
    /// </summary>
    /// <param name="item">The item.</param>
    public void OnItemUpdated(BaseItem item)
    {
        if (item is not Video video)
        {
            return;
        }

        if (_store.Find(video.Id) is null && (_attach.IsEmpty || !_attach.ContainsKey(video.Id)))
        {
            return;
        }

        try
        {
            using var held = _locks.TryLock(video.Id, LockWait);

            // Read again under the lock: a rename may have saved other names while this waited, and the record read
            // before the wait would put the old ones back.
            var record = _store.Find(video.Id);
            Guid from = default;
            if (record is null && !_attach.TryGetValue(video.Id, out from))
            {
                return;
            }

            if (record is null)
            {
                var rows = _rows.Read(video.Id);
                if (TrackReader.OwnAudio(rows).Count > 0 && SaveMoved(video.Id, from, rows, video) > 0)
                {
                    _rows.Write(video.Id, rows, CancellationToken.None);
                }

                return;
            }

            var check = _verify.TryRemove(video.Id, out var fileTitles);
            var stored = _rows.Read(video.Id);
            if (!check && record.OrphanedUtc is null && OverrideRules.ShowsNames(stored, record))
            {
                return;
            }

            var titles = check ? new GivenTitles(fileTitles!) : (IFileTitleSource)_store;
            var identity = Settled(video, record) ?? FileIdentity.FromItem(video);
            Reapply(video, record, stored, identity, titles, check ? "after a save of a changed file" : "after Jellyfin saved the item", CancellationToken.None);
        }
        catch (Exception ex)
        {
            Failed(video.Id, ex, "after Jellyfin saved the item");
        }
    }

    /// <summary>
    /// A new item (<c>ILibraryManager.ItemAdded</c>): an orphaned record of the same id is the item's again; otherwise,
    /// when the new file has the size and last-write time of a recorded file at another path, the new item may take
    /// that record once its streams are read. One look at the file's entry, only while there are records. Never throws.
    /// </summary>
    /// <param name="item">The item.</param>
    public void OnItemAdded(BaseItem item)
    {
        if (item is not Video video || string.IsNullOrEmpty(video.Path))
        {
            return;
        }

        try
        {
            if (!_store.TryGetCurrent(out var document) || document.Items.Count == 0)
            {
                return;
            }

            if (document.Items.TryGetValue(video.Id, out var own))
            {
                if (own.OrphanedUtc is not null)
                {
                    _store.Enqueue(d => OverrideRules.Unorphan(d, video.Id), "an item is back");
                    _logger.LogInformation("Track Names: item {ItemId} is in the library again, with its kept track names", N(video.Id));
                }

                return;
            }

            var file = FileIdentity.FromFileSystem(video.Path);
            var moved = _store.FindByFile(file)
                .Where(p => p.Key != video.Id && FileIdentity.Compare(p.Value.File, file!) == FileIdentityMatch.Moved)
                .OrderBy(p => p.Value.OrphanedUtc is null)
                .ToList();
            if (moved.Count == 1 || (moved.Count > 1 && moved[0].Value.OrphanedUtc is not null && moved[1].Value.OrphanedUtc is null))
            {
                _attach[video.Id] = moved[0].Key;
                _logger.LogDebug("Track Names: new item {ItemId} may be item {From}'s moved file", N(video.Id), N(moved[0].Key));
            }
        }
        catch (Exception ex)
        {
            Failed(video.Id, ex, "when the item was added");
        }
    }

    /// <summary>
    /// An item that left the library (<c>ILibraryManager.ItemRemoved</c>): its record stays, orphaned, for
    /// <see cref="OverrideRules.OrphanDays"/> days. Never throws.
    /// </summary>
    /// <param name="item">The item.</param>
    public void OnItemRemoved(BaseItem item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            _verify.TryRemove(item.Id, out _);
            _attach.TryRemove(item.Id, out _);
            if (_store.Find(item.Id) is { OrphanedUtc: null })
            {
                var now = Now();
                _store.Enqueue(d => OverrideRules.Orphan(d, item.Id, now), "an item left the library");
                _logger.LogInformation(
                    "Track Names: item {ItemId} left the library; its kept track names wait {Days} days for it to come back",
                    N(item.Id),
                    OverrideRules.OrphanDays);
            }
        }
        catch (Exception ex)
        {
            Failed(item.Id, ex, "when the item was removed");
        }
    }

    /// <summary>
    /// Checks every record and puts names back where the rows don't show them (at startup and daily): an item that is
    /// gone is orphaned, an orphan whose item is back is taken again, and with <paramref name="prune"/> orphans older than
    /// <see cref="OverrideRules.OrphanDays"/> days are removed. Only the database is read, unless an item's own size or
    /// time is missing (then one look at its file's entry).
    /// </summary>
    /// <param name="reason">Why it runs, for the result and the log.</param>
    /// <param name="prune">Whether to remove old orphans.</param>
    /// <param name="progress">The progress, 0 to 100.</param>
    /// <param name="cancellationToken">Stops between items.</param>
    /// <returns>What it did.</returns>
    public async Task<OverridePassResult> RunPassAsync(string reason, bool prune, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var started = Now();
        int items = 0, rewritten = 0, stale = 0, dropped = 0, orphaned = 0, pruned = 0, skipped = 0;
        var outcome = "Completed";
        try
        {
            if (prune)
            {
                IReadOnlyList<Guid> gone = [];
                await _store.UpdateAsync(d => OverrideRules.Prune(d, Now(), out gone), cancellationToken).ConfigureAwait(false);
                pruned = gone.Count;
                foreach (var id in gone)
                {
                    _logger.LogInformation(
                        "Track Names removed the kept track names of item {ItemId}: it left the library more than {Days} days ago",
                        N(id),
                        OverrideRules.OrphanDays);
                }
            }

            if (!_store.TryGetCurrent(out var document))
            {
                throw PluginException.Unavailable("Track Names can't read its kept track names.");
            }

            var library = _library();
            var all = document.Items.ToList();
            for (var i = 0; i < all.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(100.0 * i / all.Count);
                var (id, record) = (all[i].Key, all[i].Value);
                items++;
                if (library?.GetItemById(id) is not Video video)
                {
                    if (record.OrphanedUtc is null && library is not null)
                    {
                        var now = Now();
                        await _store.UpdateAsync(d => OverrideRules.Orphan(d, id, now), cancellationToken).ConfigureAwait(false);
                        orphaned++;
                        _logger.LogInformation("Track Names: item {ItemId} isn't in the library; its kept track names wait {Days} days for it", N(id), OverrideRules.OrphanDays);
                    }

                    continue;
                }

                try
                {
                    using var held = await _locks.LockAsync(id, cancellationToken).ConfigureAwait(false);
                    record = _store.Find(id);
                    if (record is null)
                    {
                        continue;
                    }

                    _verify.TryRemove(id, out _);
                    var identity = Settled(video, record);
                    if (identity is null)
                    {
                        // Jellyfin's view of the file can't be told, and the file on disk isn't the recorded one: the
                        // rows may be the recorded file's or a newer one's. The next probe decides.
                        skipped++;
                        continue;
                    }

                    var stored = _rows.Read(id);
                    var (decision, wrote) = Reapply(video, record, stored, identity, _store, reason, cancellationToken);
                    rewritten += wrote > 0 ? 1 : 0;
                    stale += decision.Tracks.Count(t => t.Action == TrackAction.Stale && t.Record.State != OverrideState.Stale);
                    dropped += decision.Tracks.Count(t => t.Action == TrackAction.Drop);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    skipped++;
                    Failed(id, ex, "in the " + reason + " check");
                }
            }

            await _store.FlushAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            outcome = "Cancelled";
            throw;
        }
        catch (Exception)
        {
            outcome = "Failed";
            throw;
        }
        finally
        {
            var result = new OverridePassResult
            {
                Reason = reason,
                StartedUtc = started,
                FinishedUtc = Now(),
                Items = items,
                Rewritten = rewritten,
                Stale = stale,
                Dropped = dropped,
                Orphaned = orphaned,
                Pruned = pruned,
                Skipped = skipped,
                Outcome = outcome
            };
            Volatile.Write(ref _lastPass, result);
            progress?.Report(100);
            _logger.LogInformation(
                "Track Names' {Reason} check of kept track names: {Outcome}; {Items} items, {Rewritten} put back, {Stale} stale, {Dropped} now in the file, {Orphaned} gone, {Pruned} removed, {Skipped} skipped",
                reason,
                outcome,
                items,
                rewritten,
                stale,
                dropped,
                orphaned,
                pruned,
                skipped);
        }

        return Volatile.Read(ref _lastPass)!;
    }

    /// <summary>
    /// Reads an item's audio tracks with the file's own titles: Jellyfin's rows, and the record's titles for a track that
    /// shows a kept name.
    /// </summary>
    /// <param name="item">The item (one version).</param>
    /// <returns>The tracks.</returns>
    public ItemTracks ReadTracks(Video item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return TrackReader.FromStreams(item.Id, FileIdentity.FromItem(item), item.RunTimeTicks, item.Container, _rows.Read(item.Id), _store);
    }

    /// <summary>
    /// Keeps names in Jellyfin for some of an item's tracks: the record first, then the rows, under the item's lock. A
    /// name that is the file's own title takes the track's kept name away instead.
    /// </summary>
    /// <param name="item">The item (one version).</param>
    /// <param name="changes">The names, checked; one per position.</param>
    /// <param name="changedBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the lock or the store.</param>
    /// <returns>A task.</returns>
    /// <exception cref="PluginException">400 for a position the file doesn't have; 503 when the names can't be saved.</exception>
    public async Task RenameAsync(Video item, IReadOnlyList<TrackNameChange> changes, Guid? changedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(changes);
        _store.Documents.ThrowIfReadOnly();
        using var held = await _locks.LockAsync(item.Id, cancellationToken).ConfigureAwait(false);
        var rows = _rows.Read(item.Id);
        var identity = Identity(item);
        var tracks = TrackReader.FromStreams(item.Id, identity, item.RunTimeTicks, item.Container, rows, _store);
        foreach (var change in changes)
        {
            if (change.AudioPosition < 1 || change.AudioPosition > tracks.Tracks.Count)
            {
                throw PluginException.Invalid(string.Create(
                    CultureInfo.InvariantCulture,
                    $"The file has no audio track {change.AudioPosition}: it has {tracks.Tracks.Count}."));
            }
        }

        var now = Now();
        var name = ItemName(item);
        var titles = new Dictionary<int, string?>();
        var entries = new List<HistoryEntry>();
        var saved = await _store.UpdateAsync(
            document =>
            {
                titles.Clear();
                entries.Clear();
                document.Items.TryGetValue(item.Id, out var existing);
                var record = (existing ?? new OverrideItemRecord()) with { Name = name, File = identity, OrphanedUtc = null };
                foreach (var change in changes)
                {
                    var track = tracks.Tracks[change.AudioPosition - 1];
                    var fingerprint = TrackFingerprint.Of(tracks, track);
                    var previous = record.Track(change.AudioPosition);
                    if (string.Equals(change.Name, track.FileTitle, StringComparison.Ordinal))
                    {
                        record = record.WithTrack(change.AudioPosition, null);
                        titles[change.AudioPosition] = track.FileTitle;
                        if (previous is not null)
                        {
                            entries.Add(NameEntry(HistoryKinds.Reset, item.Id, item, change.AudioPosition, track.StoredTitle, track.FileTitle, fingerprint, previous, null, changedBy, now));
                        }

                        continue;
                    }

                    if (previous is { State: OverrideState.Applied }
                        && string.Equals(previous.Name, change.Name, StringComparison.Ordinal)
                        && string.Equals(previous.Kind, change.Kind, StringComparison.Ordinal)
                        && previous.Fingerprint == fingerprint)
                    {
                        // The same name and kind on the same track: nothing changes, so the record keeps who named it and
                        // when (an undo of that naming stays possible), and nothing is recorded.
                        titles[change.AudioPosition] = change.Name;
                        continue;
                    }

                    var at = previous is not null && previous.ChangedUtc >= now ? previous.ChangedUtc.AddTicks(1) : now;
                    var next = new OverrideTrackRecord
                    {
                        AudioPosition = change.AudioPosition,
                        Fingerprint = fingerprint,
                        Name = change.Name,
                        Kind = change.Kind,
                        Source = OverrideSources.Manual,
                        ChangedBy = changedBy,
                        ChangedUtc = at,
                        State = OverrideState.Applied
                    };
                    record = record.WithTrack(change.AudioPosition, next);
                    titles[change.AudioPosition] = change.Name;
                    entries.Add(NameEntry(HistoryKinds.Rename, item.Id, item, change.AudioPosition, track.StoredTitle, change.Name, fingerprint, previous, next, changedBy, now));
                }

                return document.WithItem(item.Id, record);
            },
            cancellationToken).ConfigureAwait(false);

        _verify.TryRemove(item.Id, out _);
        _attach.TryRemove(item.Id, out _);

        // The rows again, never the ones read before the wait for the store: a save of the item's streams may have gone
        // on without the lock meanwhile (it waits at most LockWait), and those rows must not be written back over it.
        var fresh = _rows.Read(item.Id);
        if (SameAudio(rows, fresh))
        {
            if (OverrideRules.ApplyTitles(fresh, titles) > 0)
            {
                _rows.Write(item.Id, fresh, CancellationToken.None);
            }
        }
        else if (saved.Items.TryGetValue(item.Id, out var record))
        {
            // Jellyfin read the file again while the names were saved: they are decided against what it read.
            _logger.LogInformation("Track Names: Jellyfin read item {ItemId}'s file again while its track names were saved; they are checked against it", N(item.Id));
            Reapply(item, record, fresh, OnDisk(item.Path, item) ?? identity, _store, "after a rename met a save of the file", CancellationToken.None);
        }

        _logger.LogInformation(
            "Track Names: {UserId} named tracks {Positions} of item {ItemId} in Jellyfin",
            changedBy?.ToString("N", CultureInfo.InvariantCulture) ?? "an API key",
            string.Join(", ", changes.Select(c => c.AudioPosition)),
            N(item.Id));
        await RecordAsync(entries).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes a track's kept name away: the file's own title back in the rows first, then the record, under the item's
    /// lock. For an item no longer in the library only the record goes.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="item">The item, when it is in the library.</param>
    /// <param name="audioPosition">The track's position.</param>
    /// <param name="changedBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the lock or the store.</param>
    /// <returns>Whether the track had a kept name.</returns>
    /// <exception cref="PluginException">503 when the record can't be saved.</exception>
    public async Task<bool> ResetAsync(Guid itemId, Video? item, int audioPosition, Guid? changedBy, CancellationToken cancellationToken)
    {
        _store.Documents.ThrowIfReadOnly();
        using var held = await _locks.LockAsync(itemId, cancellationToken).ConfigureAwait(false);
        var record = _store.Find(itemId);
        var kept = record?.Track(audioPosition);
        if (kept is null)
        {
            return false;
        }

        var shown = kept.State == OverrideState.Applied ? kept.Name : kept.FileTitle;
        // The track as it is now, as a rename to the file's own name records it, so the reset can be undone while the
        // track stays the same (a stale name's recorded fingerprint is the old track's).
        var fingerprint = kept.Fingerprint;
        if (item is not null)
        {
            var rows = _rows.Read(itemId);
            var tracks = TrackReader.FromStreams(itemId, Identity(item), item.RunTimeTicks, item.Container, rows, _store);
            if (audioPosition <= tracks.Tracks.Count)
            {
                fingerprint = TrackFingerprint.Of(tracks, tracks.Tracks[audioPosition - 1]);
            }

            var own = TrackReader.OwnAudio(rows);
            shown = audioPosition <= own.Count ? own[audioPosition - 1].Title : shown;
            if (audioPosition <= own.Count && string.Equals(own[audioPosition - 1].Title, kept.Name, StringComparison.Ordinal))
            {
                own[audioPosition - 1].Title = kept.FileTitle;
                _rows.Write(itemId, rows, CancellationToken.None);
            }
        }

        var removed = false;
        await _store.UpdateAsync(
            document =>
            {
                removed = document.Items.TryGetValue(itemId, out var now) && now.Track(audioPosition) is { } track && track.SameNaming(kept);
                return removed ? document.WithItem(itemId, now!.WithTrack(audioPosition, null)) : document;
            },
            cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "Track Names: {UserId} reset track {Position} of item {ItemId} to the file's own name",
            changedBy?.ToString("N", CultureInfo.InvariantCulture) ?? "an API key",
            audioPosition,
            N(itemId));
        if (removed)
        {
            var entry = NameEntry(HistoryKinds.Reset, itemId, item, audioPosition, shown, kept.FileTitle, fingerprint, kept, null, changedBy, Now()) with
            {
                ItemName = item is null ? record!.Name : ItemName(item),
                Path = item?.Path ?? record!.File.Path,
                VersionName = VersionNames.Of(item?.Path ?? record!.File.Path)
            };
            await RecordAsync([entry]).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Undoes a change of a track's name in Jellyfin (an audit-log entry): puts the track's kept name back as it was
    /// before (<see cref="HistoryEntry.Before"/>; none: the file's own name), under the item's lock, the record first,
    /// then the rows. Refused when the track has changed since: its kept name is no longer the one the change left
    /// (a later rename or reset, a stale mark), or the track is no longer the one named (its fingerprint).
    /// </summary>
    /// <param name="item">The item, when it is in the library.</param>
    /// <param name="entry">The entry to undo: a rename or a reset in Jellyfin.</param>
    /// <param name="changedBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the lock or the store.</param>
    /// <returns>The undo's own entry, not recorded yet.</returns>
    /// <exception cref="PluginException">409 when the track changed since (the message says how; the code is one of
    /// <see cref="UndoRefusals"/>); 503 when the change can't be saved.</exception>
    public async Task<HistoryEntry> UndoAsync(Video? item, HistoryEntry entry, Guid? changedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var position = entry.AudioPosition ?? throw UndoRefusals.Refuse(UndoRefusals.NotUndoable, "That entry isn't a change of a track's name.");
        _store.Documents.ThrowIfReadOnly();
        if (item is null)
        {
            throw UndoRefusals.Refuse(UndoRefusals.NotInLibrary, "The item isn't in the library any more, so its track can't be changed back.");
        }

        using var held = await _locks.LockAsync(item.Id, cancellationToken).ConfigureAwait(false);
        if (UndoRefusals.Check(entry, _store.Find(item.Id)?.Track(position)) is { } refused)
        {
            throw refused;
        }

        var rows = _rows.Read(item.Id);
        var identity = Identity(item);
        var tracks = TrackReader.FromStreams(item.Id, identity, item.RunTimeTicks, item.Container, rows, _store);
        if (position > tracks.Tracks.Count)
        {
            throw UndoRefusals.Refuse(
                UndoRefusals.TrackChanged,
                string.Create(CultureInfo.InvariantCulture, $"The file has {tracks.Tracks.Count} audio tracks now; track {position} is gone. Nothing was changed."));
        }

        var track = tracks.Tracks[position - 1];
        var fingerprint = TrackFingerprint.Of(tracks, track);
        if (UndoRefusals.CheckTrack(entry, fingerprint) is { } changed)
        {
            throw changed;
        }

        var now = Now();
        var (restore, note) = Restorable(entry.Before, fingerprint, position, now);
        var title = restore is { State: OverrideState.Applied } ? restore.Name : track.FileTitle;
        HistoryEntry? undo = null;
        OverrideTrackRecord? replaced = null;
        var saved = await _store.UpdateAsync(
            document =>
            {
                document.Items.TryGetValue(item.Id, out var existing);
                replaced = existing?.Track(position);
                if (UndoRefusals.Check(entry, replaced) is { } late)
                {
                    throw late;
                }

                var record = (existing ?? new OverrideItemRecord()) with { Name = ItemName(item), File = identity, OrphanedUtc = null };
                undo = NameEntry(restore is null ? HistoryKinds.Reset : HistoryKinds.Rename, item.Id, item, position, track.StoredTitle, title, fingerprint, replaced, restore, changedBy, now) with
                {
                    UndoOf = entry.Id,
                    Detail = note
                };
                return document.WithItem(item.Id, record.WithTrack(position, restore));
            },
            cancellationToken).ConfigureAwait(false);

        _verify.TryRemove(item.Id, out _);
        _attach.TryRemove(item.Id, out _);
        var fresh = _rows.Read(item.Id);
        if (SameAudio(rows, fresh))
        {
            if (OverrideRules.ApplyTitles(fresh, new Dictionary<int, string?> { [position] = title }) > 0)
            {
                _rows.Write(item.Id, fresh, CancellationToken.None);
            }
        }
        else if (saved.Items.TryGetValue(item.Id, out var record))
        {
            _logger.LogInformation("Track Names: Jellyfin read item {ItemId}'s file again while a change was undone; the names are checked against it", N(item.Id));
            Reapply(item, record, fresh, OnDisk(item.Path, item) ?? identity, _store, "after an undo met a save of the file", CancellationToken.None);
        }
        else if (replaced is not null)
        {
            var own = TrackReader.OwnAudio(fresh);
            if (position <= own.Count && string.Equals(own[position - 1].Title, replaced.Name, StringComparison.Ordinal))
            {
                own[position - 1].Title = replaced.FileTitle;
                _rows.Write(item.Id, fresh, CancellationToken.None);
            }
        }

        _logger.LogInformation(
            "Track Names: {UserId} undid a change of track {Position} of item {ItemId}",
            changedBy?.ToString("N", CultureInfo.InvariantCulture) ?? "an API key",
            position,
            N(item.Id));
        return undo!;
    }

    // The record an undo puts back: the one before the change, except that an applied name whose track no longer checks
    // Same against the track now (the rows changed under a later change, a fallback that hadn't looked yet) comes back
    // stale (TrackChanged) and is never written; the note says so in the undo's entry.
    private static (OverrideTrackRecord? Restore, string? Note) Restorable(OverrideTrackRecord? before, TrackFingerprint current, int position, DateTime now)
    {
        if (before is not { State: OverrideState.Applied })
        {
            return (before, null);
        }

        var match = TrackFingerprint.Match(before.Fingerprint, current);
        if (match == TrackMatch.Same)
        {
            return (before, null);
        }

        var detail = match == TrackMatch.SameTrackNewTitle
            ? "The file names it \"" + current.FileTitle + "\" now, not \"" + before.FileTitle + "\""
            : "Differs in " + string.Join(", ", TrackFingerprint.Differences(before.Fingerprint, current));
        var stale = before with { State = OverrideState.Stale, StaleReason = StaleReasons.TrackChanged, StaleDetail = detail, StaleUtc = now };
        var note = string.Create(
            CultureInfo.InvariantCulture,
            $"Track {position} isn't the track \"{before.Name}\" was given to any more ({detail}), so the name was put back as a stale name and isn't shown: the file's own name is. Rename the track to use it again.");
        return (stale, note);
    }

    // The decorator's step for an item with a record; returns how many titles it wrote.
    private int SaveWithNames(Guid itemId, OverrideItemRecord record, IReadOnlyList<MediaStream> streams)
    {
        var item = Item(itemId);
        var path = item?.Path ?? record.File.Path;
        var file = OnDisk(path, item) ?? new FileIdentity(path, null, null);
        record = Touched(itemId, record, file);
        var match = FileIdentity.Compare(record.File, file);
        var settled = match is FileIdentityMatch.Same or FileIdentityMatch.Moved;
        var current = TrackReader.FromStreams(itemId, file, settled ? item?.RunTimeTicks : null, item?.Container, streams, NoStoredNames.Instance);
        var decision = OverrideRules.Decide(itemId, record, current, Words);
        var written = OverrideRules.ApplyTitles(streams, Desired(decision));
        if (!settled)
        {
            // The length is checked after the save, with the item Jellyfin saved (OnItemUpdated).
            _verify[itemId] = current.Tracks.ToDictionary(t => t.AudioPosition, t => t.FileTitle);
        }

        Commit(decision, takeChangedFile: settled, "Jellyfin read the file again");
        return written;
    }

    // A moved file's new item takes the record (the decorator's step, or the fallback's with the stored rows); returns how
    // many titles it wrote into the streams.
    private int SaveMoved(Guid itemId, Guid from, IReadOnlyList<MediaStream> streams, Video? item = null)
    {
        _attach.TryRemove(itemId, out _);
        var record = _store.Find(from);
        item ??= Item(itemId);
        if (record is null || item is null)
        {
            return 0;
        }

        var file = OnDisk(item.Path, item);
        if (file is null || FileIdentity.Compare(record.File, file) != FileIdentityMatch.Moved)
        {
            return 0;
        }

        if (record.OrphanedUtc is null && record.File.Path is { } old && File.Exists(old))
        {
            _logger.LogInformation(
                "Track Names: new item {ItemId} has a copy of item {From}'s file, which is still there; the kept track names stay with {From}",
                N(itemId),
                N(from),
                N(from));
            return 0;
        }

        var current = TrackReader.FromStreams(itemId, file, item.RunTimeTicks, item.Container, streams, NoStoredNames.Instance);
        var decision = OverrideRules.Decide(itemId, record, current, Words);
        if (!decision.AllApplied)
        {
            _logger.LogInformation(
                "Track Names: new item {ItemId} has item {From}'s file at another path, but its tracks don't all match; the kept track names stay with {From}",
                N(itemId),
                N(from),
                N(from));
            return 0;
        }

        var written = OverrideRules.ApplyTitles(streams, Desired(decision));
        _store.Enqueue(d => OverrideRules.Reattach(d, from, decision), "a moved file");
        _logger.LogInformation("Track Names: item {From}'s file moved; its kept track names now belong to item {ItemId}", N(from), N(itemId));
        return written;
    }

    // Decides on the stored rows and writes them when they need it; returns the decision and how many titles changed.
    private (OverrideDecision Decision, int Written) Reapply(Video item, OverrideItemRecord record, IReadOnlyList<MediaStream> rows, FileIdentity file, IFileTitleSource titles, string why, CancellationToken cancellationToken)
    {
        record = Touched(item.Id, record, file);
        var current = TrackReader.FromStreams(item.Id, file, item.RunTimeTicks, item.Container, rows, titles);
        var decision = OverrideRules.Decide(item.Id, record, current, Words);
        if (decision.File == FileIdentityMatch.Changed)
        {
            // The changed file becomes the record's (Commit): with a sample of its content, when it is the file on disk.
            decision = decision with { Current = decision.Current with { File = Sampled(decision.Current.File) } };
        }

        var written = OverrideRules.ApplyTitles(rows, Desired(decision));
        if (written > 0)
        {
            _rows.Write(item.Id, rows, cancellationToken);
            _logger.LogDebug("Track Names put back {Count} kept track names of item {ItemId} ({Why})", written, N(item.Id), why);
        }

        Commit(decision, takeChangedFile: true, why);
        return (decision, written);
    }

    // Queues a decision's record changes, and logs the names that went or went stale.
    private void Commit(OverrideDecision decision, bool takeChangedFile, string why)
    {
        foreach (var track in decision.Tracks)
        {
            if (track.Action == TrackAction.Stale && track.Record.State != OverrideState.Stale)
            {
                _logger.LogInformation(
                    "Track Names: the kept name of track {Position} of item {ItemId} is no longer put back ({Reason}: {Detail}); {Why}",
                    track.AudioPosition,
                    N(decision.ItemId),
                    track.StaleReason,
                    track.StaleDetail,
                    why);
            }
            else if (track.Action == TrackAction.Drop)
            {
                _logger.LogInformation(
                    "Track Names: the file now names track {Position} of item {ItemId} as its kept name does; the kept name goes",
                    track.AudioPosition,
                    N(decision.ItemId));
            }
        }

        if (decision.ChangesRecord || decision.Record.OrphanedUtc is not null)
        {
            var now = Now();
            var history = _history;
            var entries = new List<HistoryEntry>();
            // The entries are recorded once the change is written, so a stale mark that failed to save isn't in the
            // history; and before the store's flush ends, so whoever waits for the store finds them queued.
            _store.Enqueue(
                d =>
                {
                    entries.Clear();
                    var next = OverrideRules.Commit(d, decision, now, takeChangedFile, clearOrphan: true);
                    if (history is not null && !ReferenceEquals(next, d))
                    {
                        entries.AddRange(Transitions(d, next, decision, now));
                    }

                    return next;
                },
                why,
                history is null ? null : () =>
                {
                    if (entries.Count > 0)
                    {
                        _ = history.Record(entries.ToList());
                    }
                });
        }
    }

    // The titles a decision wants in the rows: each name that is put back, and the file's own title where a row still
    // shows a name that isn't.
    private static Dictionary<int, string?> Desired(OverrideDecision decision)
    {
        var titles = new Dictionary<int, string?>();
        foreach (var track in decision.Tracks)
        {
            if (track.Current is null)
            {
                continue;
            }

            if (track.Action == TrackAction.Apply)
            {
                titles[track.AudioPosition] = track.Record.Name;
            }
            else if (string.Equals(track.Current.StoredTitle, track.Record.Name, StringComparison.Ordinal))
            {
                titles[track.AudioPosition] = track.Current.FileTitle;
            }
        }

        return titles;
    }

    // The file as the item's rows know it, for a check of stored rows: Jellyfin's own view when it has a size and a
    // time; else the file's entry when that is the recorded file; else null (can't be told).
    private static FileIdentity? Settled(Video video, OverrideItemRecord record)
    {
        var known = FileIdentity.FromItem(video);
        if (FileIdentity.Compare(record.File, known) != FileIdentityMatch.Unknown)
        {
            return known;
        }

        var onDisk = FileIdentity.FromFileSystem(video.Path);
        return onDisk is not null && FileIdentity.Compare(record.File, onDisk) is FileIdentityMatch.Same or FileIdentityMatch.Moved ? onDisk : null;
    }

    // The file a rename records: Jellyfin's view (the rows are of it), else the file's entry; with a sample of its
    // content when it is the file on disk.
    private static FileIdentity Identity(Video item)
    {
        var known = FileIdentity.FromItem(item);
        return Sampled(known is { Size: not null, LastWriteUtc: not null } ? known : FileIdentity.FromFileSystem(item.Path) ?? known);
    }

    // An identity with a sample of the file's content (FileSample), taken only when the file on disk is that identity;
    // a folder or a file that changed since has none.
    private static FileIdentity Sampled(FileIdentity file)
    {
        if (file.Sample is not null || FileIdentity.FromFileSystem(file.Path) is not { } onDisk || FileIdentity.Compare(file, onDisk) != FileIdentityMatch.Same)
        {
            return file;
        }

        return FileSample.Of(file.Path) is { } sample ? file with { Sample = sample } : file;
    }

    // The file now, from one look at its entry; a Blu-ray or DVD folder (no file) as Jellyfin's item knows it: the
    // folder's time, and the size the probe found.
    private static FileIdentity? OnDisk(string? path, Video? item)
    {
        var file = FileIdentity.FromFileSystem(path);
        return file is null && item is not null && !string.IsNullOrEmpty(path) && Directory.Exists(path) ? FileIdentity.FromItem(item) : file;
    }

    // Whether two reads of an item's rows have the same audio tracks in the same places, titles aside.
    private static bool SameAudio(IReadOnlyList<MediaStream> before, IReadOnlyList<MediaStream> now)
    {
        var a = TrackReader.OwnAudio(before);
        var b = TrackReader.OwnAudio(now);
        return a.Count == b.Count && a.Zip(b).All(p =>
            p.First.Index == p.Second.Index
            && string.Equals(p.First.Codec, p.Second.Codec, StringComparison.OrdinalIgnoreCase)
            && p.First.Channels == p.Second.Channels
            && string.Equals(p.First.Language, p.Second.Language, StringComparison.OrdinalIgnoreCase)
            && p.First.BitRate == p.Second.BitRate
            && p.First.SampleRate == p.Second.SampleRate
            && string.Equals(p.First.Profile, p.Second.Profile, StringComparison.Ordinal)
            && string.Equals(p.First.ChannelLayout, p.Second.ChannelLayout, StringComparison.Ordinal));
    }

    // A record whose file is the one now by content, though its time changed: the same size and the same sample
    // (FileSample: a touch, or tags rewritten in place). The record takes the new time (queued) and the record returned
    // has it, so the decision takes the file for the recorded one. Read only for a record with a sample, and only then.
    private OverrideItemRecord Touched(Guid itemId, OverrideItemRecord record, FileIdentity file)
    {
        if (record.File.Sample is not { } sample
            || file.Size is null
            || file.Size != record.File.Size
            || FileIdentity.Compare(record.File, file) != FileIdentityMatch.Changed
            || !string.Equals(FileSample.Of(file.Path), sample, StringComparison.Ordinal))
        {
            return record;
        }

        var taken = file with { Sample = sample };
        var recorded = record.File;
        _store.Enqueue(d => OverrideRules.Retime(d, itemId, recorded, taken), "a file with a new time and the same content");
        _logger.LogDebug("Track Names: item {ItemId}'s file has a new time but the same content; its kept track names stay", N(itemId));
        return record with { File = taken };
    }

    private static string? ItemName(BaseItem item) => VersionNames.ItemName(item);

    // An entry for a change of a track's name in Jellyfin, by an administrator (or an API key).
    private static HistoryEntry NameEntry(string kind, Guid itemId, Video? item, int position, string? oldName, string? newName, TrackFingerprint? fingerprint, OverrideTrackRecord? before, OverrideTrackRecord? after, Guid? by, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        ChangedUtc = now,
        ChangedBy = by,
        Source = HistorySources.Manual,
        Kind = kind,
        Where = HistoryWhere.Jellyfin,
        ItemId = itemId,
        ItemName = item is null ? null : ItemName(item),
        VersionName = VersionNames.Of(item?.Path),
        Path = item?.Path,
        AudioPosition = position,
        OldName = oldName,
        NewName = newName,
        Fingerprint = fingerprint,
        Before = before,
        After = after
    };

    // The entries for what Track Names itself did to kept names in a commit: a name that went stale, a name the file now
    // has itself. Only what the commit changed: the document before and after it.
    private static List<HistoryEntry> Transitions(OverridesDocument before, OverridesDocument after, OverrideDecision decision, DateTime now)
    {
        var entries = new List<HistoryEntry>();
        if (!before.Items.TryGetValue(decision.ItemId, out var was))
        {
            return entries;
        }

        after.Items.TryGetValue(decision.ItemId, out var later);
        foreach (var made in decision.Tracks)
        {
            var old = was.Track(made.AudioPosition);
            if (old is null || !old.SameNaming(made.Record) || old.State != OverrideState.Applied)
            {
                continue;
            }

            var next = later?.Track(made.AudioPosition);
            string kind;
            string? shown;
            string detail;
            if (made.Action == TrackAction.Stale && next is { State: OverrideState.Stale } && next.SameNaming(old))
            {
                kind = HistoryKinds.Stale;
                shown = made.Current?.FileTitle ?? old.FileTitle;
                detail = made.StaleReason + (string.IsNullOrEmpty(made.StaleDetail) ? string.Empty : ": " + made.StaleDetail);
            }
            else if (made.Action == TrackAction.Drop && next is null)
            {
                kind = HistoryKinds.Dropped;
                shown = old.Name;
                detail = "The file now gives the track this name itself.";
            }
            else
            {
                continue;
            }

            entries.Add(new HistoryEntry
            {
                Id = Guid.NewGuid(),
                ChangedUtc = now,
                Source = HistorySources.System,
                Kind = kind,
                Where = HistoryWhere.Jellyfin,
                ItemId = decision.ItemId,
                ItemName = was.Name,
                VersionName = VersionNames.Of(decision.Current.File.Path ?? was.File.Path),
                Path = decision.Current.File.Path ?? was.File.Path,
                AudioPosition = made.AudioPosition,
                OldName = old.Name,
                NewName = shown,
                Detail = detail,
                Fingerprint = old.Fingerprint,
                Before = old,
                After = next
            });
        }

        return entries;
    }

    // Records entries in the audit log, when there is one; never throws.
    private Task RecordAsync(IReadOnlyCollection<HistoryEntry> entries)
        => _history is null || entries.Count == 0 ? Task.CompletedTask : _history.Record(entries);

    private static string N(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    private DateTime Now() => _store.Time.GetUtcNow().UtcDateTime;

    private TrackNameWords Words() => new(_configuration.GetConfiguration().GenericNameWords);

    private Video? Item(Guid itemId) => _library()?.GetItemById(itemId) as Video;

    private void Failed(Guid itemId, Exception ex, string when)
    {
        if (_failedItems.TryAdd(itemId, 0))
        {
            _logger.LogWarning(ex, "Track Names couldn't handle the kept track names of item {ItemId} {When}", N(itemId), when);
        }
        else
        {
            _logger.LogDebug(ex, "Track Names couldn't handle the kept track names of item {ItemId} {When}", N(itemId), when);
        }
    }

    // The file's own titles the decorator saw, for the check after the save.
    private sealed class GivenTitles(IReadOnlyDictionary<int, string?> titles) : IFileTitleSource
    {
        public bool TryGetFileTitle(Guid itemId, int audioPosition, string? storedTitle, out string? fileTitle)
            => titles.TryGetValue(audioPosition, out fileTitle);
    }
}
