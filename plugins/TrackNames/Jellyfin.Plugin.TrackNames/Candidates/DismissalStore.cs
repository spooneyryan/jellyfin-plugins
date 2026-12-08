using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// <c>data/tracknames/dismissed.json</c> through the kit's JSON store: the items marked "Not a commentary".
/// </summary>
/// <remarks>
/// Nothing else holds the dismissals, so the store keeps the kit's rule: a file it can't read (and no readable
/// <c>.bak</c>) leaves it read-only, never empty, and then no scan runs (it would list the dismissed items again). The
/// plugin has no recovery page yet (<c>recoveryPage: false</c>).
/// </remarks>
internal sealed class DismissalStore
{
    /// <summary>The store's file name in the data folder.</summary>
    public const string FileName = "dismissed.json";

    /// <summary>
    /// Initializes a new instance of the <see cref="DismissalStore"/> class.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="logger">The store's logger.</param>
    /// <param name="time">The clock.</param>
    public DismissalStore(string file, ILogger logger, TimeProvider? time = null)
    {
        Documents = CreateStore(file, logger, time);
    }

    /// <summary>Gets the kit store.</summary>
    public JsonDocumentStore<DismissalsDocument> Documents { get; }

    /// <summary>Gets the current document.</summary>
    public DismissalsDocument Current => Documents.Current;

    /// <summary>
    /// Creates the kit store: schema version 1, no migrations, the kit's format.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    /// <param name="recoveryPage">Whether the messages send an admin to a recovery page; only the kit's conformance
    /// suite, whose messages assume one, asks for it.</param>
    /// <returns>The store.</returns>
    public static JsonDocumentStore<DismissalsDocument> CreateStore(string file, ILogger logger, TimeProvider? time = null, bool recoveryPage = false)
        => new(file, DismissalsDocument.CurrentVersion, DismissalsDocument.CreateEmpty, [], logger, JsonStoreFormat.Options, time, recoveryPage: recoveryPage);

    /// <summary>
    /// Gets the dismissed items' ids.
    /// </summary>
    /// <returns>The ids.</returns>
    public HashSet<Guid> Ids() => Current.Dismissed.Select(d => d.ItemId).ToHashSet();

    /// <summary>
    /// Adds dismissals; an item already dismissed keeps its first dismissal.
    /// </summary>
    /// <param name="dismissals">The new dismissals.</param>
    /// <param name="cancellationToken">Stops waiting for the store.</param>
    /// <returns>Each item's dismissal (the earlier one when it was already dismissed), and whether it was.</returns>
    public async Task<IReadOnlyList<(DismissalRecord Dismissal, bool AlreadyDismissed)>> AddAsync(IReadOnlyList<DismissalRecord> dismissals, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dismissals);
        var result = new List<(DismissalRecord, bool)>();
        await Documents.UpdateAsync(
            document =>
            {
                result.Clear();
                var existing = document.Dismissed.GroupBy(d => d.ItemId).ToDictionary(g => g.Key, g => g.First());
                var added = new List<DismissalRecord>();
                foreach (var dismissal in dismissals)
                {
                    if (existing.TryGetValue(dismissal.ItemId, out var earlier))
                    {
                        result.Add((earlier, true));
                        continue;
                    }

                    existing[dismissal.ItemId] = dismissal;
                    added.Add(dismissal);
                    result.Add((dismissal, false));
                }

                return added.Count == 0 ? document : document with { Dismissed = [.. document.Dismissed, .. added] };
            },
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Takes an item's dismissal back: the next scan may list it again.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="cancellationToken">Stops waiting for the store.</param>
    /// <param name="only">Takes back only a dismissal this accepts (an undo: the one dismissal it is for).</param>
    /// <returns>The dismissal taken back, or null when the item wasn't dismissed (or not so).</returns>
    public async Task<DismissalRecord?> RemoveAsync(Guid itemId, CancellationToken cancellationToken, Func<DismissalRecord, bool>? only = null)
    {
        DismissalRecord? removed = null;
        await Documents.UpdateAsync(
            document =>
            {
                removed = document.Dismissed.FirstOrDefault(d => d.ItemId == itemId && (only is null || only(d)));
                return removed is null ? document : document with { Dismissed = document.Dismissed.Where(d => d.ItemId != itemId).ToList() };
            },
            cancellationToken).ConfigureAwait(false);
        return removed;
    }
}
