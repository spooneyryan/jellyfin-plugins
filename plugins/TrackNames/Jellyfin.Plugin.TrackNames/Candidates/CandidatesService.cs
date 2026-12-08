using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.History;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// The Candidates list for the API and the Diagnostics entry, read from <see cref="CandidateStore"/>.
/// </summary>
internal sealed class CandidatesService : ITrackNamesCandidates
{
    /// <summary>A page's size when none is asked for.</summary>
    public const int DefaultLimit = 100;

    /// <summary>The largest page.</summary>
    public const int MaxLimit = 500;

    private readonly CandidateStore _store;
    private readonly Func<bool> _scanRunning;
    private readonly ILogger<CandidatesService> _logger;
    private readonly AuditLog? _history;
    private readonly Func<Guid, int, bool>? _named;

    /// <summary>
    /// Initializes a new instance of the <see cref="CandidatesService"/> class.
    /// </summary>
    /// <param name="store">The store.</param>
    /// <param name="scanRunning">Whether a scan is running.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="history">The audit log dismissals are recorded in; none in some tests.</param>
    /// <param name="named">Whether an item's track (its audio position) has a name kept in Jellyfin and shown now: such a
    /// track isn't listed any more, though the last scan found it. None in some tests.</param>
    public CandidatesService(CandidateStore store, Func<bool> scanRunning, ILogger<CandidatesService> logger, AuditLog? history = null, Func<Guid, int, bool>? named = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(scanRunning);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _scanRunning = scanRunning;
        _logger = logger;
        _history = history;
        _named = named;
    }

    /// <inheritdoc />
    public TrackNamesCandidatesDto GetPage(int? startIndex, int? limit)
    {
        var (start, take) = Page(startIndex, limit);
        _store.ThrowIfReadOnly();
        var document = _store.Current;
        var listed = Listed(document.Candidates);
        return new TrackNamesCandidatesDto
        {
            Items = listed.Skip(start).Take(take).Select(ToDto).ToList(),
            TotalRecordCount = listed.Count,
            StartIndex = start,
            DismissedCount = _store.Dismissals.Current.Dismissed.Count,
            ScanRunning = _scanRunning(),
            LastScan = ToDto(document.LastScan)
        };
    }

    /// <inheritdoc />
    public async Task<TrackNamesCandidateDismissalDto> DismissAsync(Guid itemId, Guid? dismissedBy, CancellationToken cancellationToken)
    {
        var (dismissal, already) = await _store.DismissAsync(itemId, dismissedBy, cancellationToken).ConfigureAwait(false);
        Log([(dismissal, already)], dismissedBy);
        await RecordAsync([(dismissal, already)], dismissedBy).ConfigureAwait(false);
        return ToDto(dismissal, already);
    }

    /// <inheritdoc />
    public async Task<TrackNamesCandidatesDismissResultDto> DismissAsync(IReadOnlyList<Guid>? itemIds, Guid? dismissedBy, CancellationToken cancellationToken)
    {
        var result = await _store.DismissAsync(itemIds ?? [], dismissedBy, cancellationToken).ConfigureAwait(false);
        Log(result.Dismissals, dismissedBy);
        await RecordAsync(result.Dismissals, dismissedBy).ConfigureAwait(false);
        return new TrackNamesCandidatesDismissResultDto
        {
            Items = result.Dismissals.Select(d => ToDto(d.Dismissal, d.AlreadyDismissed)).ToList(),
            NotFound = result.NotFound
        };
    }

    /// <inheritdoc />
    public TrackNamesDismissedDto GetDismissed(int? startIndex, int? limit)
    {
        var (start, take) = Page(startIndex, limit);
        _store.Dismissals.Documents.ThrowIfReadOnly();
        var dismissed = _store.Dismissals.Current.Dismissed;
        return new TrackNamesDismissedDto
        {
            Items = dismissed.Reverse().Skip(start).Take(take).Select(d => new TrackNamesDismissedItemDto
            {
                Id = d.ItemId,
                Name = d.Name,
                Path = d.File?.Path,
                DismissedUtc = d.DismissedUtc,
                DismissedBy = d.DismissedBy
            }).ToList(),
            TotalRecordCount = dismissed.Count,
            StartIndex = start
        };
    }

    /// <inheritdoc />
    public async Task UndismissAsync(Guid itemId, Guid? undoneBy, CancellationToken cancellationToken)
    {
        _store.Dismissals.Documents.ThrowIfReadOnly();
        var removed = await _store.Dismissals.RemoveAsync(itemId, cancellationToken).ConfigureAwait(false)
            ?? throw PluginException.NotFound("That item isn't dismissed.");
        _logger.LogInformation(
            "Track Names: {UserId} took back \"Not a commentary\" for item {ItemId}; the next scan may list it again",
            undoneBy?.ToString("N", CultureInfo.InvariantCulture) ?? "an API key",
            removed.ItemId.ToString("N", CultureInfo.InvariantCulture));
        if (_history is not null)
        {
            // The "Not a commentary" it takes back is marked undone, so History offers no Undo that could only fail.
            await _history.RecordUndo(
                Entry(HistoryKinds.Undismiss, removed, undoneBy),
                e => e.Kind == HistoryKinds.Dismiss && e.ItemId == removed.ItemId && e.DismissedUtc == removed.DismissedUtc).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Undoes a "Not a commentary" (an audit-log entry): takes back that dismissal, only while it is the item's.
    /// </summary>
    /// <param name="entry">The dismissal's entry.</param>
    /// <param name="undoneBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the store.</param>
    /// <returns>The undo's own entry, not recorded yet.</returns>
    /// <exception cref="PluginException">409 when the item isn't dismissed any more, or was dismissed again since;
    /// 503 when the file of the dismissed items can't be saved.</exception>
    public async Task<HistoryEntry> UndoDismissalAsync(HistoryEntry entry, Guid? undoneBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _store.Dismissals.Documents.ThrowIfReadOnly();
        var removed = await _store.Dismissals.RemoveAsync(entry.ItemId, cancellationToken, d => d.DismissedUtc == entry.DismissedUtc).ConfigureAwait(false);
        if (removed is null)
        {
            throw UndoRefusals.Refuse(
                UndoRefusals.DismissalChanged,
                _store.Dismissals.Current.Dismissed.Any(d => d.ItemId == entry.ItemId)
                    ? "The item was marked \"Not a commentary\" again since; take that back instead."
                    : "The item's \"Not a commentary\" was taken back since.");
        }

        _logger.LogInformation(
            "Track Names: {UserId} undid \"Not a commentary\" for item {ItemId}; the next scan may list it again",
            undoneBy?.ToString("N", CultureInfo.InvariantCulture) ?? "an API key",
            removed.ItemId.ToString("N", CultureInfo.InvariantCulture));
        return Entry(HistoryKinds.Undismiss, removed, undoneBy) with { UndoOf = entry.Id };
    }

    /// <summary>
    /// Gets the Diagnostics entry: the stores' status, the counts and the last scan.
    /// </summary>
    /// <returns>The entry.</returns>
    public IDictionary<string, object?> Describe()
    {
        var entry = new Dictionary<string, object?>
        {
            ["Store"] = _store.Documents.Status.ToString(),
            ["DismissalStore"] = _store.Dismissals.Documents.Status.ToString(),
            ["ScanRunning"] = _scanRunning()
        };
        if (!_store.Documents.IsReadOnly)
        {
            var document = _store.Current;
            entry["Candidates"] = document.Candidates.Count;
            entry["ProbedFiles"] = document.Probes.Count;
            entry["LastScan"] = ToDto(document.LastScan);
        }
        else
        {
            entry["StoreMessage"] = _store.Documents.StatusMessage;
        }

        if (!_store.Dismissals.Documents.IsReadOnly)
        {
            entry["Dismissed"] = _store.Dismissals.Current.Dismissed.Count;
        }
        else
        {
            entry["DismissalStoreMessage"] = _store.Dismissals.Documents.StatusMessage;
        }

        return entry;
    }

    /// <summary>
    /// Checks a page's index and size: an index from 0, a size from 1 to <see cref="MaxLimit"/>
    /// (<see cref="DefaultLimit"/> when none).
    /// </summary>
    /// <param name="startIndex">The first entry's index.</param>
    /// <param name="limit">How many.</param>
    /// <returns>The index and the size.</returns>
    /// <exception cref="PluginException">400 for a negative index or a size out of range.</exception>
    internal static (int Start, int Take) Page(int? startIndex, int? limit)
    {
        var start = startIndex ?? 0;
        var take = limit ?? DefaultLimit;
        if (start < 0)
        {
            throw PluginException.Invalid("startIndex can't be negative.");
        }

        if (take < 1 || take > MaxLimit)
        {
            throw PluginException.Invalid(string.Create(CultureInfo.InvariantCulture, $"limit must be from 1 to {MaxLimit}."));
        }

        return (start, take);
    }

    private static TrackNamesCandidateDismissalDto ToDto(DismissalRecord dismissal, bool already) => new()
    {
        Id = dismissal.ItemId,
        Name = dismissal.Name,
        DismissedUtc = dismissal.DismissedUtc,
        AlreadyDismissed = already
    };

    // The candidates without the tracks named since the scan (a name kept in Jellyfin and shown now, also one the scan
    // would list again, such as "Commentary"); an item with none left isn't listed, and one with some left takes their
    // highest score, and is sorted again (the store's order: the score, then the newest item).
    private IReadOnlyList<CandidateRecord> Listed(IReadOnlyList<CandidateRecord> candidates)
    {
        if (_named is null)
        {
            return candidates;
        }

        var listed = new List<CandidateRecord>(candidates.Count);
        var rescored = false;
        foreach (var candidate in candidates)
        {
            var tracks = candidate.Tracks.Where(t => !_named(candidate.ItemId, t.AudioPosition)).ToList();
            if (tracks.Count == candidate.Tracks.Count)
            {
                listed.Add(candidate);
            }
            else if (tracks.Count > 0)
            {
                var score = tracks.Max(t => t.Score);
                rescored |= score != candidate.Score;
                listed.Add(candidate with { Tracks = tracks, Score = score });
            }
        }

        return rescored ? CandidateStore.Sort(listed) : listed;
    }

    private static TrackNamesCandidateDto ToDto(CandidateRecord record) => new()
    {
        Id = record.ItemId,
        PrimaryItemId = record.PrimaryItemId,
        Type = record.Type,
        Name = record.Name,
        Year = record.Year,
        SeriesName = record.SeriesName,
        SeasonNumber = record.SeasonNumber,
        EpisodeNumber = record.EpisodeNumber,
        Path = record.File?.Path,
        Container = record.Container,
        DurationMs = record.DurationMs,
        AddedUtc = record.AddedUtc,
        FoundUtc = record.FoundUtc,
        Score = record.Score,
        AudioTracks = record.AudioTracks,
        FlagsRead = record.Probe?.Outcome,
        Tracks = record.Tracks.Select(t => new TrackNamesCandidateTrackDto
        {
            AudioPosition = t.AudioPosition,
            StreamIndex = t.StreamIndex,
            Title = t.Title,
            Codec = t.Codec,
            Channels = t.Channels,
            Language = t.Language,
            BitRate = t.BitRate,
            Score = t.Score,
            Kind = t.Kind,
            Reasons = t.Reasons.Select(r => new TrackNamesCandidateReasonDto { Code = r.Code, Text = r.Text }).ToList()
        }).ToList()
    };

    private static TrackNamesCandidateScanDto? ToDto(CandidateScanRecord? scan) => scan is null ? null : new()
    {
        StartedUtc = scan.StartedUtc,
        FinishedUtc = scan.FinishedUtc,
        Outcome = scan.Outcome,
        Files = scan.Files,
        Tracks = scan.Tracks,
        Candidates = scan.Candidates,
        CandidateTracks = scan.CandidateTracks,
        Dismissed = scan.Dismissed,
        Probed = scan.Probed,
        ProbesReused = scan.ProbesReused,
        ProbesWithoutFlags = scan.ProbesWithoutFlags,
        ReadErrors = scan.ReadErrors,
        TotalMs = scan.TotalMs,
        Error = scan.Error
    };

    // An entry for a dismissal or its taking back.
    private HistoryEntry Entry(string kind, DismissalRecord dismissal, Guid? by) => new()
    {
        Id = Guid.NewGuid(),
        ChangedUtc = kind == HistoryKinds.Dismiss ? dismissal.DismissedUtc : _store.Time.GetUtcNow().UtcDateTime,
        ChangedBy = by,
        Source = HistorySources.Manual,
        Kind = kind,
        ItemId = dismissal.ItemId,
        ItemName = dismissal.Name,
        VersionName = VersionNames.Of(dismissal.File?.Path),
        Path = dismissal.File?.Path,
        DismissedUtc = dismissal.DismissedUtc
    };

    // Records the dismissals made now (not the ones made before).
    private Task RecordAsync(IEnumerable<(DismissalRecord Dismissal, bool AlreadyDismissed)> dismissals, Guid? by)
        => _history is null
            ? Task.CompletedTask
            : _history.Record(dismissals.Where(d => !d.AlreadyDismissed).Select(d => Entry(HistoryKinds.Dismiss, d.Dismissal, by)).ToList());

    private void Log(IEnumerable<(DismissalRecord Dismissal, bool AlreadyDismissed)> dismissals, Guid? by)
    {
        var fresh = dismissals.Where(d => !d.AlreadyDismissed).Select(d => d.Dismissal.ItemId.ToString("N", CultureInfo.InvariantCulture)).ToList();
        if (fresh.Count > 0)
        {
            _logger.LogInformation(
                "Track Names: {UserId} marked {Count} item(s) \"Not a commentary\": {ItemIds}",
                by?.ToString("N", CultureInfo.InvariantCulture) ?? "an API key",
                fresh.Count,
                string.Join(", ", fresh));
        }
    }
}
