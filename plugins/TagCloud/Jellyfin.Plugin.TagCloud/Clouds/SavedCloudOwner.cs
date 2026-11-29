using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TagCloud.Clouds;

/// <summary>
/// The saved clouds' store and its owner for the kit's users service: counts by user, the owners'
/// last seen names, snapshots before the kit's operations, a deleted user's clouds and <i>Remap by name</i>.
/// </summary>
/// <remarks>
/// When a user is deleted, their private clouds go and their shared ones stay, owned by "Former user", until an
/// admin deletes them. The <see cref="DeletedUserPolicy.Delete"/> policy deletes the shared ones too.
/// <para>The plugin's settings page shows the store's status but has no recovery (no snapshot restore, no start empty), so
/// the store is made with <c>recoveryPage: false</c>: when its file can't be read, its message and Error tell the admin to
/// put a readable copy back with the server stopped.</para>
/// </remarks>
internal sealed class SavedCloudOwner : IUserDataOwner, IDisposable
{
    /// <summary>The store's file name in the data folder.</summary>
    public const string FileName = "clouds.json";

    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of the <see cref="SavedCloudOwner"/> class.
    /// </summary>
    /// <param name="file">The store's file.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    public SavedCloudOwner(string file, ILogger logger, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _time = time ?? TimeProvider.System;
        Store = CreateStore(file, logger, _time);
    }

    /// <inheritdoc />
    public string Name => Store.StoreName;

    /// <summary>Gets the store.</summary>
    public JsonDocumentStore<SavedCloudDocument> Store { get; }

    /// <inheritdoc />
    public bool IsReadOnly => Store.IsReadOnly;

    /// <inheritdoc />
    public KnownUsers KnownUsers => Store.Current.KnownUsers ?? KnownUsers.Empty;

    /// <summary>
    /// Creates the store over a file, by default without the kit's recovery page (see the remarks).
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    /// <param name="recoveryPage">Whether the messages send an admin to a recovery page; only the kit's conformance
    /// suite, whose messages assume one, asks for it.</param>
    /// <returns>The store.</returns>
    public static JsonDocumentStore<SavedCloudDocument> CreateStore(string file, ILogger logger, TimeProvider? time = null, bool recoveryPage = false)
        => new(file, SavedCloudDocument.CurrentVersion, SavedCloudDocument.CreateEmpty, [], logger, JsonStoreFormat.Options, time, recoveryPage: recoveryPage);

    /// <summary>
    /// Gets a document with these clouds, in the order they were saved.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="clouds">The clouds.</param>
    /// <returns>The new document.</returns>
    public static SavedCloudDocument WithClouds(SavedCloudDocument document, IEnumerable<SavedCloudRecord> clouds)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document with { Clouds = clouds.OrderBy(c => c.CreatedUtc).ThenBy(c => c.Id).ToList() };
    }

    /// <summary>
    /// Counts each user's clouds in a document.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>The counts by owner.</returns>
    public static IReadOnlyDictionary<Guid, int> CountRecordsByUser(SavedCloudDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return (document.Clouds ?? []).Where(c => c is not null).GroupBy(c => c.OwnerId).ToDictionary(g => g.Key, g => g.Count());
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<Guid, int> CountRecordsByUser() => CountRecordsByUser(Store.Current);

    /// <inheritdoc />
    public Task RefreshKnownUsersAsync(IReadOnlyDictionary<Guid, string> currentNames, CancellationToken cancellationToken)
        => Store.RefreshKnownUsersAsync(
            static document => CountRecordsByUser(document).Keys,
            static document => document.KnownUsers,
            static (document, known) => document with { KnownUsers = known },
            currentNames,
            cancellationToken);

    /// <inheritdoc />
    public Task<string?> SnapshotBeforeAsync(string operation, CancellationToken cancellationToken)
        => Store.PreOpSnapshotNameAsync(operation, cancellationToken);

    /// <inheritdoc />
    public async Task<int> HandleUserDeletedAsync(Guid userId, DeletedUserPolicy policy, CancellationToken cancellationToken)
    {
        var affected = 0;
        var removed = 0;
        await Store.UpdateAsync(
            document =>
            {
                var now = _time.GetUtcNow().UtcDateTime;
                var clouds = new List<SavedCloudRecord>();
                affected = 0;
                removed = 0;
                foreach (var cloud in document.Clouds)
                {
                    if (!cloud.OwnerId.Equals(userId))
                    {
                        clouds.Add(cloud);
                    }
                    else if (cloud.Shared && policy != DeletedUserPolicy.Delete)
                    {
                        if (!cloud.OwnerDeleted)
                        {
                            clouds.Add(cloud with { OwnerDeleted = true, UpdatedUtc = now });
                            affected++;
                        }
                        else
                        {
                            clouds.Add(cloud);
                        }
                    }
                    else
                    {
                        affected++;
                        removed++;
                    }
                }

                if (affected == 0)
                {
                    return document;
                }

                var known = document.KnownUsers ?? KnownUsers.Empty;
                return WithClouds(document, clouds) with
                {
                    KnownUsers = clouds.Exists(c => c.OwnerId.Equals(userId)) ? known : known.Without(userId)
                };
            },
            cancellationToken).ConfigureAwait(false);

        _logger.LogDebug("Saved clouds of deleted user {UserId}: {Removed} deleted, {Kept} kept as Former user's ({Policy})", userId, removed, affected - removed, policy);

        // The write that removed the user's clouds left them in the .bak; written once more, it doesn't hold them.
        if (affected > 0)
        {
            await Store.ForgetInBackupAsync(userId, _logger, cancellationToken).ConfigureAwait(false);
        }

        return affected;
    }

    /// <inheritdoc />
    public async Task<int> RemapUsersAsync(IReadOnlyDictionary<Guid, Guid> map, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(map);
        var moved = 0;
        await Store.UpdateAsync(
            document =>
            {
                moved = 0;
                var clouds = document.Clouds.Select(c =>
                {
                    if (map.TryGetValue(c.OwnerId, out var newId) && !newId.Equals(c.OwnerId))
                    {
                        moved++;
                        return c with { OwnerId = newId, OwnerDeleted = false };
                    }

                    return c;
                }).ToList();
                return moved == 0
                    ? document
                    : WithClouds(document, clouds) with { KnownUsers = (document.KnownUsers ?? KnownUsers.Empty).Remap(map) };
            },
            cancellationToken).ConfigureAwait(false);
        return moved;
    }

    /// <inheritdoc />
    public void Dispose() => Store.Dispose();
}
