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
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Activity;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Lifecycle;

/// <summary>
/// What the lifecycle tells the admin: banners, Activity Log entries, the server log's lines and Diagnostics' parts.
/// </summary>
internal sealed partial class RatingsLibraryConsumer
{
    /// <summary>
    /// The dashboard banner's text (it names the other title at a rating's place too).
    /// </summary>
    /// <param name="count">The Ambiguous rows.</param>
    /// <returns>The sentence.</returns>
    public static string AmbiguousBanner(int count)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{count} {(count == 1 ? "rating" : "ratings")} could not be relinked automatically because several copies match or another title is at their place. Review them in Data → Detached & ambiguous.");

    /// <summary>
    /// The name of the Activity Log entry for held ratings an admin detached.
    /// </summary>
    /// <param name="count">The ratings detached.</param>
    /// <returns>The name.</returns>
    public static string HeldDetachedActivityName(int count)
        => count == 1
            ? "User Ratings: an admin detached 1 kept rating"
            : string.Create(CultureInfo.InvariantCulture, $"User Ratings: an admin detached {count} kept ratings");

    /// <summary>
    /// The Activity Log entry's name.
    /// </summary>
    /// <param name="count">The new Ambiguous rows.</param>
    /// <returns>The name.</returns>
    public static string AmbiguousActivityName(int count)
        => count == 1
            ? "User Ratings: 1 rating needs a manual relink"
            : string.Create(CultureInfo.InvariantCulture, $"User Ratings: {count} ratings need a manual relink");

    /// <summary>
    /// Records that the admin opened Data → Detached &amp; ambiguous (<c>Meta.AmbiguousSeenUtc</c>), which ends the banner
    /// until new Ambiguous rows come.
    /// </summary>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>A task.</returns>
    /// <exception cref="Kit.Api.PluginException">503 while the ratings database is read-only.</exception>
    public async Task MarkAmbiguousSeenAsync(CancellationToken cancellationToken)
    {
        _store.ThrowIfReadOnly();
        await _store.SetMetaAsync(AmbiguousSeenUtcKey, FormatTime(Now()), cancellationToken).ConfigureAwait(false);
    }

    // One line per batch: Information when a rating was detached, held, moved or left for a manual relink, Debug when the
    // batch only refreshed snapshots (a metadata refresh) or touched no rated item.
    private void LogBatch(IDictionary<string, object?> summary, int relinked)
    {
        static int Of(IDictionary<string, object?> s, string key) => s.TryGetValue(key, out var v) && v is int n ? n : 0;
        var changed = Of(summary, "Detached") + Of(summary, "Held") + Of(summary, "Swept") + Of(summary, "Merged") + Of(summary, "Relocated") + Of(summary, "Ambiguous") + relinked;
        Logger.Log(
            changed > 0 ? LogLevel.Information : LogLevel.Debug,
            "Library change batch: {Added} added, {Updated} updated, {Removed} removed, {RemovedFolders} removed folders (full pass {FullPass}); ratings detached {Detached}, held {Held}, swept {Swept}, refreshed {Refreshed}, merged {Merged}, relocated {Relocated}, relinked {Relinked}, new ambiguous {Ambiguous}; {ElapsedMs} ms",
            Of(summary, "Added"),
            Of(summary, "Updated"),
            Of(summary, "Removed"),
            Of(summary, "RemovedFolders"),
            summary["FullPass"],
            Of(summary, "Detached"),
            Of(summary, "Held"),
            Of(summary, "Swept"),
            Of(summary, "Refreshed"),
            Of(summary, "Merged"),
            Of(summary, "Relocated"),
            relinked,
            Of(summary, "Ambiguous"),
            summary["Milliseconds"]);
    }

    // A lookup that threw (the library or user manager): the caller falls back for that one rating and logs it at Debug.
    // The first since the last pass summary is logged at Warning too, so a manager failing for every call shows at the
    // default level.
    private void NoteLookupFailure(Exception ex)
    {
        if (Interlocked.Increment(ref _lookupFailures) == 1)
        {
            Logger.LogWarning(ex, "A library or user lookup failed; the ratings it concerned are left as they are and the next pass tries again");
        }
    }

    // The count of failed lookups since the last report, at Warning when there were any. Only batches, the verify sweep
    // and the resolve report it, so the count also holds the lookups of other paths since then (the move journal,
    // Detach now, the merged versions step): the line names the pass that reported it, not the one that failed.
    private void ReportLookupFailures(string pass)
    {
        var failures = Interlocked.Exchange(ref _lookupFailures, 0);
        if (failures > 0)
        {
            Logger.LogWarning("{Count} library or user lookups failed since the last report, counted at the end of {Pass}; the ratings they concerned are left as they are", failures, pass);
        }
    }

    // Up to MaxIdsInLog ids, then how many more.
    internal static string FirstIds(IEnumerable<Guid> ids)
    {
        var all = ids.ToList();
        return string.Join(", ", all.Take(MaxIdsInLog))
            + (all.Count > MaxIdsInLog ? string.Create(CultureInfo.InvariantCulture, $" and {all.Count - MaxIdsInLog} more") : string.Empty);
    }

    // The last reattach from the archive's ratings left there because their members rated the items again since.
    private Dictionary<string, object?>? DescribeArchiveSuperseded()
    {
        lock (_statusLock)
        {
            return _archiveSuperseded is { } last
                ? new Dictionary<string, object?>(StringComparer.Ordinal) { ["LastRunUtc"] = last.Utc, ["Count"] = last.Count }
                : null;
        }
    }

    private List<IDictionary<string, object?>> DescribeHeld()
    {
        PruneHeld();
        lock (_statusLock)
        {
            return _held.OrderBy(h => h.Value.SinceUtc).ThenBy(h => h.Key)
                .Select(h => (IDictionary<string, object?>)new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ItemId"] = h.Key,
                    ["Reason"] = h.Value.Reason,
                    ["MassDetach"] = h.Value.MassDetach,
                    ["SinceUtc"] = h.Value.SinceUtc,
                    ["RatingIds"] = h.Value.RatingIds
                })
                .ToList();
        }
    }

    private void LogAmbiguous(WriteOutcome outcome)
    {
        // The count is the Warning of ReportAmbiguousAsync (one per batch or pass); each rating's reason here at Debug.
        foreach (var (ratingId, itemId, reason, candidates) in outcome.Ambiguous)
        {
            Logger.LogDebug(
                "Rating {RatingId} (item {ItemId}) needs a manual relink: {Reason}, candidates {Candidates}",
                ratingId,
                itemId,
                reason,
                string.Join(", ", candidates));
        }
    }

    // One Activity Log entry for the held ratings an admin detached, by id.
    private async Task ReportHeldDetachedAsync(IReadOnlyList<(Guid RatingId, Guid ItemId, string Reason)> detached, Guid? adminId, CancellationToken cancellationToken)
    {
        if (detached.Count == 0 || _activity is null)
        {
            return;
        }

        var ratings = detached.Select(d => d.RatingId).ToList();
        var items = detached.Select(d => d.ItemId).Distinct().ToList();
        var named = string.Join(", ", ratings.Take(MaxIdsInActivity)) + (ratings.Count > MaxIdsInActivity ? string.Create(CultureInfo.InvariantCulture, $" and {ratings.Count - MaxIdsInActivity} more") : string.Empty);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _activity.CreateAsync(new ActivityLog(HeldDetachedActivityName(ratings.Count), HeldDetachedActivityType, adminId ?? Guid.Empty)
            {
                ShortOverview = "An admin detached ratings kept on items that are gone.",
                Overview = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Detached from Data → Detached & ambiguous (Detach now): ratings {named} on {items.Count} {(items.Count == 1 ? "item" : "items")} ({string.Join(", ", items.Take(MaxIdsInActivity))})."),
                LogSeverity = LogLevel.Information,
                DateCreated = Now()
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "The Activity Log entry for {Count} held ratings an admin detached couldn't be written", ratings.Count);
        }
    }

    private void LogDetached(WriteOutcome outcome, string why)
    {
        foreach (var item in outcome.Detached.GroupBy(d => (d.ItemId, d.Reason)))
        {
            Logger.LogDebug(
                "{Count} ratings on item {ItemId} detached ({Reason}: {Why}): {RatingIds}",
                item.Count(),
                item.Key.ItemId,
                item.Key.Reason,
                why,
                string.Join(", ", item.Select(d => d.RatingId)));
        }

        if (outcome.Detached.Count > 0)
        {
            Logger.LogInformation(
                "{Count} ratings on {Items} items detached ({Why}): {RatingIds}",
                outcome.Detached.Count,
                outcome.Detached.Select(d => d.ItemId).Distinct().Count(),
                why,
                FirstIds(outcome.Detached.Select(d => d.RatingId)));
        }
    }

    // Each rating at Debug; the pass's summary at Information, except where the caller writes its own (the move journal).
    private void LogMoves(WriteOutcome outcome, string how, bool summarize = true)
    {
        foreach (var (ratingId, from, to, strength, source) in outcome.Moved)
        {
            if (from == to)
            {
                // Its item back with the same id (never "moved from X to X").
                Logger.LogDebug("Rating {RatingId} reattached to item {ItemId} ({How}: {Strength}, {Source})", ratingId, to, how, strength, source);
            }
            else
            {
                Logger.LogDebug("Rating {RatingId} moved from item {FromItemId} to item {ToItemId} ({How}: {Strength}, {Source})", ratingId, from, to, how, strength, source);
            }
        }

        foreach (var (loserId, itemId, winnerId) in outcome.Conflicts)
        {
            Logger.LogDebug(
                "Rating {RatingId} was detached as Ambiguous: its member's newer rating {WinnerId} is on item {ItemId} (one rating per member and item: the newer one stays)",
                loserId,
                winnerId,
                itemId);
        }

        if (summarize)
        {
            LogMovesSummary(outcome, how);
        }
    }

    // The pass's one Information summary of its moves and conflicts; nothing when there were none.
    private void LogMovesSummary(WriteOutcome outcome, string how)
    {
        if (outcome.Moved.Count > 0 || outcome.Conflicts.Count > 0)
        {
            var reattached = outcome.Moved.Count(m => m.FromItemId == m.ToItemId);
            Logger.LogInformation(
                "{How}: {Moved} ratings moved to another item, {Reattached} reattached to their own, {Conflicts} detached as Ambiguous (their member's newer rating is on the item): {RatingIds}",
                how,
                outcome.Moved.Count - reattached,
                reattached,
                outcome.Conflicts.Count,
                FirstIds(outcome.Moved.Select(m => m.RatingId).Concat(outcome.Conflicts.Select(c => c.LoserId))));
        }
    }

    // Inside a batch the batch counts the new Ambiguous rows and writes one Activity Log entry at its end; elsewhere (the
    // verify sweep, the catch-up, the daily re-resolution) each pass writes its own.
    private Task NoteAmbiguousAsync(int count, CancellationToken cancellationToken)
    {
        if (count <= 0)
        {
            return Task.CompletedTask;
        }

        if (_tally.Value is { } tally)
        {
            tally.Add(count);
            return Task.CompletedTask;
        }

        return ReportAmbiguousAsync(count, cancellationToken);
    }

    /// <summary>
    /// Writes the Activity Log entry for new Ambiguous rows, as a batch does (also for a
    /// Remap by name that made some), and its Warning; nothing for none.
    /// </summary>
    /// <param name="count">The new Ambiguous rows.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task.</returns>
    internal async Task ReportAmbiguousAsync(int count, CancellationToken cancellationToken)
    {
        if (count <= 0)
        {
            return;
        }

        Logger.LogWarning("{Count} ratings need a manual relink: several copies match, the member already rated the copy, or another title is at their place (Data > Detached & ambiguous)", count);
        if (_activity is null)
        {
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _activity.CreateAsync(new ActivityLog(AmbiguousActivityName(count), ActivityType, Guid.Empty)
            {
                ShortOverview = "Several copies match, or another title is at their place, so they were left detached.",
                Overview = "User Ratings And Reviews couldn't relink these ratings automatically because several copies of their items match, the member already rated the copy, or the item now at their place is another title (or another kind without an id in common). Review them in Dashboard → Plugins → User Ratings And Reviews → Data → Detached & ambiguous.",
                LogSeverity = LogLevel.Warning,
                DateCreated = Now()
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "The Activity Log entry for {Count} ratings that need a manual relink couldn't be written", count);
        }
    }
}
