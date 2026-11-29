using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kit.Storage;

/// <summary>
/// Registers the daily snapshot of a plugin's <see cref="JsonDocumentStore{TDoc}"/> (the SQLite database gets its own
/// from <c>AddKitSqliteDatabase</c>).
/// </summary>
internal static class KitStorageServiceCollectionExtensions
{
    /// <summary>The step's default name, as Diagnostics <c>Maintenance</c> lists it.</summary>
    public const string SnapshotsStep = "Snapshots";

    /// <summary>The result's value for a store that is read-only: the store writes no snapshot then.</summary>
    public const string SkippedReadOnly = "ReadOnly";

    /// <summary>The result's value when the setting, held to its range, is 0.</summary>
    public const string SkippedOff = "SnapshotsToKeep is 0";

    /// <summary>The result's value when the store wrote no snapshot for another reason.</summary>
    public const string SkippedNotWritten = "NotWritten";

    /// <summary>
    /// Adds the daily snapshot of a JSON store to the plugin's maintenance, first among its steps
    /// (<see cref="KitMaintenanceOrder.Snapshots"/>): one snapshot in the store's own
    /// <see cref="JsonDocumentStore{TDoc}.SnapshotDirectory"/>, the oldest rotated out beyond the setting. The setting
    /// is read at every run and held to 0 to <paramref name="maxToKeep"/>
    /// (<see cref="SnapshotRotation.DailySnapshotsToKeep"/>); a value outside that range is logged as a Warning, once per
    /// maintenance run however many stores read it (<see cref="SnapshotsToKeepSetting"/>). A
    /// plugin with several stores calls it once per store, each with its own <paramref name="stepName"/>. The step
    /// runs when the plugin also calls <c>AddKitMaintenance</c> and declares its maintenance task.
    /// </summary>
    /// <typeparam name="TDoc">The store's document type.</typeparam>
    /// <param name="services">The server's service collection.</param>
    /// <param name="store">Gets the store, when the step runs.</param>
    /// <param name="snapshotsToKeep">Gets the plugin's <c>SnapshotsToKeep</c> setting, when the step runs.</param>
    /// <param name="stepName">The step's name for logs and Diagnostics; <see cref="SnapshotsStep"/> by default.</param>
    /// <param name="maxToKeep">The most snapshots the setting may ask for; <see cref="SnapshotRotation.MaxDailySnapshots"/>
    /// by default, less when the plugin's settings page offers less.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddKitJsonStoreSnapshots<TDoc>(
        this IServiceCollection services,
        Func<IServiceProvider, JsonDocumentStore<TDoc>> store,
        Func<IServiceProvider, int> snapshotsToKeep,
        string stepName = SnapshotsStep,
        int maxToKeep = SnapshotRotation.MaxDailySnapshots)
        where TDoc : class, IVersionedDocument
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(snapshotsToKeep);
        ArgumentException.ThrowIfNullOrEmpty(stepName);
        ArgumentOutOfRangeException.ThrowIfNegative(maxToKeep);
        return services.AddKitMaintenanceStep(stepName, KitMaintenanceOrder.Snapshots, (provider, cancellationToken) => DailySnapshotAsync(
            store(provider),
            snapshotsToKeep(provider),
            maxToKeep,
            provider.KitLogger(KitLogComponents.Storage),
            cancellationToken));
    }

    /// <summary>
    /// Takes a JSON store's daily snapshot as the step does, for a caller that runs it outside the maintenance.
    /// </summary>
    /// <typeparam name="TDoc">The store's document type.</typeparam>
    /// <param name="store">The store.</param>
    /// <param name="snapshotsToKeep">The <c>SnapshotsToKeep</c> setting as stored.</param>
    /// <param name="maxToKeep">The most snapshots the setting may ask for.</param>
    /// <param name="logger">The logger for a setting outside its range (<see cref="SnapshotsToKeepSetting"/>).</param>
    /// <param name="cancellationToken">Cancels waiting for another snapshot.</param>
    /// <returns>What was done, for Diagnostics <c>Maintenance</c>: <c>Keep</c> (the setting as used), <c>Snapshot</c>
    /// (the new file's name, or null) and <c>Skipped</c> (why none was written, or null); <c>Configured</c> is added only
    /// when the stored setting was outside its range.</returns>
    public static async Task<IDictionary<string, object?>?> DailySnapshotAsync<TDoc>(
        JsonDocumentStore<TDoc> store,
        int snapshotsToKeep,
        int maxToKeep,
        ILogger logger,
        CancellationToken cancellationToken)
        where TDoc : class, IVersionedDocument
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        var keep = SnapshotsToKeepSetting.Hold(snapshotsToKeep, maxToKeep, store.FilePath, logger);
        var path = await store.SnapshotAsync(keep, cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Keep"] = keep,
            ["Snapshot"] = path is null ? null : Path.GetFileName(path),
            ["Skipped"] = path is not null ? null : store.IsReadOnly ? SkippedReadOnly : keep == 0 ? SkippedOff : SkippedNotWritten
        };
        if (keep != snapshotsToKeep)
        {
            result["Configured"] = snapshotsToKeep;
        }

        return result;
    }
}
