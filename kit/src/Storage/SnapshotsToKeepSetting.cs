using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Jellyfin.Plugin.Kit.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kit.Storage;

/// <summary>
/// Reads a <c>SnapshotsToKeep</c> setting for a daily snapshot step, the JSON store's and the SQLite database's alike:
/// held to its range (<see cref="SnapshotRotation.DailySnapshotsToKeep"/>), and a value outside it named in one Warning per
/// maintenance run, however many of the plugin's stores read the setting in that run.
/// </summary>
internal static class SnapshotsToKeepSetting
{
    // The out-of-range values already named in a run, per run (KitMaintenance.CurrentRun); a finished run's entry goes with it.
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<(int Configured, int Max), byte>> _warned = new();

    /// <summary>
    /// Holds the setting to 0 to <paramref name="max"/>. A value outside that range is logged as a Warning the first time
    /// in a maintenance run (every time outside one), and at Debug for each store.
    /// </summary>
    /// <param name="configured">The setting as stored.</param>
    /// <param name="max">The most snapshots the setting may ask for.</param>
    /// <param name="file">The store's file, for the Debug line.</param>
    /// <param name="logger">The step's logger.</param>
    /// <returns>The number of daily snapshots to keep.</returns>
    public static int Hold(int configured, int max, string file, ILogger logger)
    {
        var keep = SnapshotRotation.DailySnapshotsToKeep(configured, max);
        if (keep == configured)
        {
            return keep;
        }

        var run = KitMaintenance.CurrentRun;
        if (run is null || _warned.GetOrCreateValue(run).TryAdd((configured, max), 0))
        {
            logger.LogWarning("SnapshotsToKeep is {Configured}, outside 0 to {Max}; the daily snapshots keep {Keep}", configured, max, keep);
        }

        logger.LogDebug("The daily snapshot of {File} keeps {Keep}: SnapshotsToKeep is {Configured}", file, keep, configured);
        return keep;
    }
}
