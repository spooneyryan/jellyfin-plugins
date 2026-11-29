using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kit.Users;

/// <summary>
/// What every <see cref="IUserDataOwner"/> over a <see cref="JsonDocumentStore{TDoc}"/> does the same way: the
/// refresh of the users' last seen names, and the second write after a deleted user's records are removed (its
/// pre-operation snapshot is the store's own <see cref="JsonDocumentStore{TDoc}.PreOpSnapshotNameAsync"/>). An owner
/// calls these from its own members, so a rule is changed in one place.
/// </summary>
internal static class JsonUserDataOwnerExtensions
{
    /// <summary>
    /// Refreshes the <see cref="KnownUsers"/> a document keeps with the server's names
    /// (<see cref="KnownUsers.Refresh"/>), as <see cref="IUserDataOwner.RefreshKnownUsersAsync"/> asks: the file is
    /// written only when a name changed or an id was added. Nothing is done while the store is read-only.
    /// </summary>
    /// <typeparam name="TDoc">The store's document type.</typeparam>
    /// <param name="store">The store.</param>
    /// <param name="storedUserIds">The user ids the document holds records of.</param>
    /// <param name="knownUsers">Gets the document's known users; <c>null</c> reads as none.</param>
    /// <param name="withKnownUsers">Gives the document with other known users.</param>
    /// <param name="currentNames">The server's users, id to name.</param>
    /// <param name="cancellationToken">Cancels waiting for the store.</param>
    /// <returns>Whether the document was written.</returns>
    public static async Task<bool> RefreshKnownUsersAsync<TDoc>(
        this JsonDocumentStore<TDoc> store,
        Func<TDoc, IEnumerable<Guid>> storedUserIds,
        Func<TDoc, KnownUsers?> knownUsers,
        Func<TDoc, KnownUsers, TDoc> withKnownUsers,
        IReadOnlyDictionary<Guid, string> currentNames,
        CancellationToken cancellationToken)
        where TDoc : class, IVersionedDocument
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(storedUserIds);
        ArgumentNullException.ThrowIfNull(knownUsers);
        ArgumentNullException.ThrowIfNull(withKnownUsers);
        ArgumentNullException.ThrowIfNull(currentNames);
        if (store.IsReadOnly)
        {
            return false;
        }

        var changed = false;
        await store.UpdateAsync(
            document =>
            {
                var next = RefreshKnownUsers(document, storedUserIds, knownUsers, withKnownUsers, currentNames);
                changed = !ReferenceEquals(next, document);
                return next;
            },
            cancellationToken).ConfigureAwait(false);
        return changed;
    }

    /// <summary>
    /// The change <see cref="RefreshKnownUsersAsync"/> makes, for an owner that writes through its own lock or wrapper
    /// instead of the store's <c>UpdateAsync</c>.
    /// </summary>
    /// <typeparam name="TDoc">The document type.</typeparam>
    /// <param name="document">The document.</param>
    /// <param name="storedUserIds">The user ids the document holds records of.</param>
    /// <param name="knownUsers">Gets the document's known users; <c>null</c> reads as none.</param>
    /// <param name="withKnownUsers">Gives the document with other known users.</param>
    /// <param name="currentNames">The server's users, id to name.</param>
    /// <returns>The same instance when no name changed, so nothing is written; else the document with the new names.</returns>
    public static TDoc RefreshKnownUsers<TDoc>(
        TDoc document,
        Func<TDoc, IEnumerable<Guid>> storedUserIds,
        Func<TDoc, KnownUsers?> knownUsers,
        Func<TDoc, KnownUsers, TDoc> withKnownUsers,
        IReadOnlyDictionary<Guid, string> currentNames)
        where TDoc : class
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(storedUserIds);
        ArgumentNullException.ThrowIfNull(knownUsers);
        ArgumentNullException.ThrowIfNull(withKnownUsers);
        ArgumentNullException.ThrowIfNull(currentNames);
        var known = knownUsers(document) ?? KnownUsers.Empty;
        var refreshed = known.Refresh(storedUserIds(document), currentNames);
        return ReferenceEquals(refreshed, known) ? document : withKnownUsers(document, refreshed);
    }

    /// <summary>
    /// Call after a deleted user's records were removed from the store
    /// (<see cref="IUserDataOwner.HandleUserDeletedAsync"/>): the removing write left the document from before in the
    /// store's <c>.bak</c>, which would hold the user's records until the next write. This writes once more
    /// (<see cref="JsonDocumentStore{TDoc}.RefreshBackupAsync"/>). It never throws for a failed refresh: the removal is
    /// already saved, so the caller goes on (an owner's audit record, its log line) and a Warning says the backup may still
    /// hold the records. The store logs the failed write itself, as an Error with the exception.
    /// </summary>
    /// <typeparam name="TDoc">The store's document type.</typeparam>
    /// <param name="store">The store.</param>
    /// <param name="userId">The deleted user, for the log.</param>
    /// <param name="logger">The owner's logger.</param>
    /// <param name="cancellationToken">
    /// Not used for the refresh: the removal it completes is already saved, so it always runs (waiting for the store's
    /// writer lock, which every write releases when it finishes). Kept so an owner passes its token like for its other calls.
    /// </param>
    /// <returns>Whether no earlier version of the data is left beside the file.</returns>
    public static async Task<bool> ForgetInBackupAsync<TDoc>(this JsonDocumentStore<TDoc> store, Guid userId, ILogger logger, CancellationToken cancellationToken)
        where TDoc : class, IVersionedDocument
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        bool refreshed;
        Exception? failure = null;
        try
        {
            refreshed = await store.RefreshBackupAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (PluginException)
        {
            // The store has logged the failed write, with the exception, as an Error.
            refreshed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            refreshed = false;
            failure = ex;
        }

        if (!refreshed)
        {
            logger.LogWarning(
                failure,
                "The backup of {File} couldn't be refreshed after the records of deleted user {UserId} were removed; it may hold them until the next write",
                store.FilePath,
                userId);
        }

        return refreshed;
    }
}
