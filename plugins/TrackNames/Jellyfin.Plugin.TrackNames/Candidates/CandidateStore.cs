using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// <c>data/tracknames/candidates.json</c> through the kit's JSON store: the last scan's candidates and the flags it read;
/// with the dismissals beside it (<see cref="DismissalStore"/>, <c>dismissed.json</c>).
/// </summary>
/// <remarks>
/// <para>A scan rebuilds the candidates; a file the store can't read (and no readable <c>.bak</c>) leaves it read-only,
/// as the kit does, and then a scan fails with the kit's message and writes nothing. The plugin has no recovery page yet,
/// so the store is made with <c>recoveryPage: false</c>.</para>
/// <para>A dismissal is written to <c>dismissed.json</c> first, then the item leaves the candidates. A scan saving its
/// result leaves out every item dismissed by then, so a dismissal made while a scan runs wins either way.</para>
/// </remarks>
internal sealed class CandidateStore
{
    /// <summary>The store's file name in the data folder.</summary>
    public const string FileName = "candidates.json";

    /// <summary>The most items one bulk dismissal takes.</summary>
    public const int MaxDismissAtOnce = 500;

    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of the <see cref="CandidateStore"/> class.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="dismissals">The dismissals.</param>
    /// <param name="logger">The store's logger.</param>
    /// <param name="time">The clock.</param>
    public CandidateStore(string file, DismissalStore dismissals, ILogger logger, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(dismissals);
        _time = time ?? TimeProvider.System;
        Dismissals = dismissals;
        Documents = CreateStore(file, logger, _time);
    }

    /// <summary>Gets the kit store.</summary>
    public JsonDocumentStore<CandidatesDocument> Documents { get; }

    /// <summary>Gets the dismissals.</summary>
    public DismissalStore Dismissals { get; }

    /// <summary>Gets the clock.</summary>
    public TimeProvider Time => _time;

    /// <summary>Gets the current document.</summary>
    public CandidatesDocument Current => Documents.Current;

    /// <summary>
    /// Creates the kit store: schema version 1, no migrations, the kit's format.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    /// <param name="recoveryPage">Whether the messages send an admin to a recovery page; only the kit's conformance
    /// suite, whose messages assume one, asks for it.</param>
    /// <returns>The store.</returns>
    public static JsonDocumentStore<CandidatesDocument> CreateStore(string file, ILogger logger, TimeProvider? time = null, bool recoveryPage = false)
        => new(file, CandidatesDocument.CurrentVersion, CandidatesDocument.CreateEmpty, [], logger, JsonStoreFormat.Options, time, recoveryPage: recoveryPage);

    /// <summary>
    /// Gets a document with a scan's result: the dismissed items left out, each item's first-found time kept from the
    /// document's earlier candidates, highest score first.
    /// </summary>
    /// <param name="document">The document as it is now.</param>
    /// <param name="candidates">The scan's candidates.</param>
    /// <param name="probes">The scan's probes, used or made.</param>
    /// <param name="scan">How the scan went.</param>
    /// <param name="dismissed">The items dismissed by now.</param>
    /// <returns>The new document.</returns>
    public static CandidatesDocument WithScan(
        CandidatesDocument document,
        IEnumerable<CandidateRecord> candidates,
        IEnumerable<ProbeRecord> probes,
        CandidateScanRecord scan,
        IReadOnlySet<Guid> dismissed)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(probes);
        ArgumentNullException.ThrowIfNull(dismissed);
        var found = document.Candidates.GroupBy(c => c.ItemId).ToDictionary(g => g.Key, g => g.First().FoundUtc);
        var list = candidates
            .Where(c => !dismissed.Contains(c.ItemId))
            .Select(c => found.TryGetValue(c.ItemId, out var first) ? c with { FoundUtc = first } : c)
            .ToList();
        return document with { Candidates = Sort(list), Probes = probes.ToList(), LastScan = scan };
    }

    /// <summary>
    /// Sorts candidates: highest score first, then the newest item, then by name and id.
    /// </summary>
    /// <param name="candidates">The candidates.</param>
    /// <returns>The sorted list.</returns>
    public static IReadOnlyList<CandidateRecord> Sort(IEnumerable<CandidateRecord> candidates)
        => candidates
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.AddedUtc ?? DateTime.MinValue)
            .ThenBy(c => c.SeriesName ?? c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.SeasonNumber)
            .ThenBy(c => c.EpisodeNumber)
            .ThenBy(c => c.ItemId)
            .ToList();

    /// <summary>
    /// Throws when a scan couldn't save: either store read-only.
    /// </summary>
    /// <exception cref="PluginException">503 with the kit's message.</exception>
    public void ThrowIfReadOnly()
    {
        Dismissals.Documents.ThrowIfReadOnly();
        Documents.ThrowIfReadOnly();
    }

    /// <summary>
    /// Saves a scan's result.
    /// </summary>
    /// <param name="candidates">The candidates.</param>
    /// <param name="probes">The probes, used or made.</param>
    /// <param name="scan">How the scan went.</param>
    /// <param name="cancellationToken">Stops waiting for the store.</param>
    /// <returns>A task.</returns>
    public Task SaveScanAsync(IReadOnlyList<CandidateRecord> candidates, IReadOnlyList<ProbeRecord> probes, CandidateScanRecord scan, CancellationToken cancellationToken)
        => Documents.UpdateAsync(d => WithScan(d, candidates, probes, scan, Dismissals.Ids()), cancellationToken);

    /// <summary>
    /// Records how a scan that didn't finish went, keeping the earlier candidates and probes.
    /// </summary>
    /// <param name="scan">How it went.</param>
    /// <param name="cancellationToken">Stops waiting for the store.</param>
    /// <returns>A task.</returns>
    public Task SaveUnfinishedScanAsync(CandidateScanRecord scan, CancellationToken cancellationToken)
        => Documents.UpdateAsync(d => d with { LastScan = scan }, cancellationToken);

    /// <summary>
    /// Marks items "Not a commentary": they leave the candidates and no scan lists them again.
    /// </summary>
    /// <param name="itemIds">The items (candidates' ids); repeats count once.</param>
    /// <param name="by">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the store.</param>
    /// <returns>Each found item's dismissal and whether it was dismissed before, and the ids that are neither candidates
    /// nor dismissed.</returns>
    /// <exception cref="PluginException">400 for more than <see cref="MaxDismissAtOnce"/> items or none; 503 when a
    /// store can't be written.</exception>
    public async Task<DismissResult> DismissAsync(IReadOnlyCollection<Guid> itemIds, Guid? by, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var ids = itemIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            throw PluginException.Invalid("ItemIds holds no item.");
        }

        if (ids.Count > MaxDismissAtOnce)
        {
            throw PluginException.Invalid(string.Create(CultureInfo.InvariantCulture, $"ItemIds holds more than {MaxDismissAtOnce} items."));
        }

        ThrowIfReadOnly();
        var dismissed = Dismissals.Current.Dismissed.GroupBy(d => d.ItemId).ToDictionary(g => g.Key, g => g.First());
        var candidates = Current.Candidates.GroupBy(c => c.ItemId).ToDictionary(g => g.Key, g => g.First());
        var now = _time.GetUtcNow().UtcDateTime;
        var fresh = new List<DismissalRecord>();
        var notFound = new List<Guid>();
        foreach (var id in ids)
        {
            if (candidates.TryGetValue(id, out var candidate))
            {
                fresh.Add(new DismissalRecord
                {
                    ItemId = id,
                    Name = candidate.SeriesName is null ? candidate.Name : candidate.SeriesName + " - " + candidate.Name,
                    File = candidate.File,
                    DismissedUtc = now,
                    DismissedBy = by
                });
            }
            else if (dismissed.TryGetValue(id, out var earlier))
            {
                fresh.Add(earlier);
            }
            else
            {
                notFound.Add(id);
            }
        }

        var results = fresh.Count == 0 ? [] : await Dismissals.AddAsync(fresh, cancellationToken).ConfigureAwait(false);
        var gone = results.Select(r => r.Dismissal.ItemId).ToHashSet();
        if (gone.Count > 0)
        {
            await Documents.UpdateAsync(
                document => document.Candidates.Any(c => gone.Contains(c.ItemId))
                    ? document with { Candidates = document.Candidates.Where(c => !gone.Contains(c.ItemId)).ToList() }
                    : document,
                cancellationToken).ConfigureAwait(false);
        }

        return new DismissResult(results, notFound);
    }

    /// <summary>
    /// Marks one item "Not a commentary".
    /// </summary>
    /// <param name="itemId">The item (a candidate's id).</param>
    /// <param name="by">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">Stops waiting for the store.</param>
    /// <returns>The dismissal, and whether it was already dismissed.</returns>
    /// <exception cref="PluginException">404 when the item is neither a candidate nor dismissed.</exception>
    public async Task<(DismissalRecord Dismissal, bool AlreadyDismissed)> DismissAsync(Guid itemId, Guid? by, CancellationToken cancellationToken)
    {
        var result = await DismissAsync([itemId], by, cancellationToken).ConfigureAwait(false);
        return result.Dismissals.Count == 1 ? result.Dismissals[0] : throw PluginException.NotFound("That item isn't on the Candidates list.");
    }
}
