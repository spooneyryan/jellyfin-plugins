using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Lifecycle;

/// <summary>
/// Merged versions: ratings moved to the primary version, and where a relink lands.
/// </summary>
internal sealed partial class RatingsLibraryConsumer
{
    /// <summary>
    /// The daily maintenance's merged-version step (<see cref="MergedVersionsStep"/>): versions merged while
    /// the server was off, or by a change no batch carried, never reach step 3 of a batch, so every rated item is looked up
    /// and the attached ratings on one that is now a merged version (<c>PrimaryVersionId</c>, its primary in the library)
    /// move to the primary as step 3 moves them: under the conflict rule, each one only when its member can open the primary
    /// (the others stay on the version and are counted in <c>Stayed</c>), logged <c>Relink</c> with the
    /// reason <c>MergedVersion</c>, with one Activity Log entry for the Ambiguous rows the run created. Nothing while the
    /// data is read-only.
    /// </summary>
    /// <param name="cancellationToken">Cancels the step between items.</param>
    /// <returns>What was done, for Diagnostics (the maintenance's result).</returns>
    public async Task<IDictionary<string, object?>> MergeVersionsAsync(CancellationToken cancellationToken)
    {
        var started = Now();
        if (_store.IsReadOnly)
        {
            return Pass(MergedVersionsStep, started, "ReadOnly");
        }

        var ids = _store.GetAttachedItemIds();
        var merged = new HashSet<Guid>();
        var views = new Dictionary<Guid, Func<BaseItem, bool>?>();
        for (var i = 0; i < ids.Count; i++)
        {
            if (i % BatchSize == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }

            if (Lookup(ids[i]) is { } item && PrimaryOf(item, null, views) is not null)
            {
                merged.Add(ids[i]);
            }
        }

        var result = Pass(MergedVersionsStep, started, null);
        result["Checked"] = ids.Count;
        result["MergedItems"] = merged.Count;
        var moved = 0;
        var tally = new AmbiguousTally();
        if (merged.Count > 0 && !_store.IsReadOnly)
        {
            var outer = _tally.Value;
            _tally.Value = tally;
            try
            {
                (_, moved) = await RefreshAsync(merged, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _tally.Value = outer;
            }

            await ReportAmbiguousAsync(tally.New, cancellationToken).ConfigureAwait(false);
        }

        result["Moved"] = moved;
        result["Stayed"] = merged.Count == 0 ? 0 : _store.GetOn(merged, includeDetached: false).Count(r => merged.Contains(r.ItemId));
        result["Ambiguous"] = tally.New;
        if (moved > 0)
        {
            Logger.LogInformation("Merged versions: {Moved} ratings moved to the primary versions of {Items} merged items", moved, merged.Count);
        }

        return result;
    }

    // Whether the rating's member has another attached rating on the item (the conflict rule's case).
    private static bool MemberRatedOther(IRatingsWriter writer, RatingRecord row, Guid itemId)
        => writer.GetAttached(row.UserId, itemId) is { } other && other.Id != row.Id;

    // Where a member's rating lands on an item: the item itself, or its primary version when it was merged into another and
    // the member can open the primary (PrimaryOf), with the landing item's snapshot and path. A rating with no member the
    // server knows (null) is looked at without a view, as the kit resolves it.
    private Landing Land(BaseItem item, Guid? userId, IDictionary<Guid, Func<BaseItem, bool>?> views)
    {
        var landing = PrimaryOf(item, userId, views) ?? item;
        return new Landing(landing.Id, CaptureOrNull(landing), landing.Path);
    }

    // The primary version an item was merged into (PrimaryVersionId: a string on 10.11, a Guid? on 12), followed to the end of a chain
    // (Jellyfin can leave A -> B when B is merged into C later) while the library has the next one (the
    // kit's LibraryPresence), and, for a member the server knows, when that member can open the last one
    // (a primary in a library the member can't open would hide their rating from them); null otherwise, and the rating
    // stays on the item. A chain longer than MaxVersionHops, or a cycle, leaves it on the item too, logged once an item.
    private BaseItem? PrimaryOf(BaseItem item, Guid? userId, IDictionary<Guid, Func<BaseItem, bool>?> views)
    {
        var visited = new HashSet<Guid> { item.Id };
        var current = item;
        var hops = 0;
        while (current is Video video && KitItemQueries.PrimaryVersionGuid(video) is { } nextId && nextId != Guid.Empty && nextId != current.Id)
        {
            if (hops == MaxVersionHops || !visited.Add(nextId))
            {
                bool first;
                lock (_statusLock)
                {
                    first = _brokenChains.Add(item.Id);
                }

                if (first)
                {
                    Logger.LogWarning("Item {ItemId}'s merged versions form {What}; its ratings stay on it", item.Id, hops == MaxVersionHops ? "a chain longer than " + MaxVersionHops.ToString(CultureInfo.InvariantCulture) : "a cycle");
                }

                return null;
            }

            if (Lookup(nextId) is not { } next)
            {
                break;
            }

            current = next;
            hops++;
        }

        if (ReferenceEquals(current, item))
        {
            return null;
        }

        return userId is not { } id || CanOpen(id, current, views) ? current : null;
    }

    // Whether a member can open an item (the kit's IdentityResolver.VisibleTo: in the library, and GetItemById in their view);
    // a member the server doesn't know (a former or orphaned one) has no view, and only the library is asked. A member the
    // server couldn't be asked about can open nothing, so the rating stays on its version.
    private bool CanOpen(Guid userId, BaseItem item, IDictionary<Guid, Func<BaseItem, bool>?> views)
    {
        if (!views.TryGetValue(userId, out var visible))
        {
            try
            {
                var user = userId == Guid.Empty ? null : _users.GetUserById(userId);
                visible = user is null ? null : IdentityResolver.VisibleTo(_library, user);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                NoteLookupFailure(ex);
                Logger.LogDebug(ex, "Could not look up user {UserId}; their rating stays on its version", userId);
                visible = static _ => false;
            }

            views[userId] = visible;
        }

        try
        {
            return visible is null || visible(item);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NoteLookupFailure(ex);
            Logger.LogDebug(ex, "Could not tell whether user {UserId} can open item {ItemId}", userId, item.Id);
            return false;
        }
    }

    // Where a relink lands (Land): the item's id, its snapshot (null when it couldn't be captured) and its path.
    private readonly record struct Landing(Guid Id, IdentitySnapshot? Identity, string? Path);
}
