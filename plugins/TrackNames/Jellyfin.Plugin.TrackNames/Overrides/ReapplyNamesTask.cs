using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// "Track Names: Re-apply track names", daily: the safety net. Checks every kept name against Jellyfin's stored
/// streams and puts it back where they don't show it, marks names stale whose track changed, finds items that left the
/// library, and removes those gone longer than 30 days; and removes history entries older than a year. It reads the
/// database only and never changes a file.
/// </summary>
public sealed class ReapplyNamesTask : IScheduledTask
{
    /// <summary>The task's key.</summary>
    public const string TaskKey = "TrackNamesReapplyNames";

    private readonly IServiceProvider _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReapplyNamesTask"/> class.
    /// </summary>
    /// <param name="services">The server's service provider.</param>
    public ReapplyNamesTask(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <inheritdoc />
    public string Name => "Track Names: Re-apply track names";

    /// <inheritdoc />
    public string Key => TaskKey;

    /// <inheritdoc />
    public string Description => "Checks the track names Track Names keeps in Jellyfin and puts back any that Jellyfin replaced with the file's own. Names whose track changed in the file are left for you to decide, and history entries older than a year are removed. It never changes a file.";

    /// <inheritdoc />
    public string Category => "Track Names";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!KitAbiGuard.IsActive(_services) || _services.GetService<OverrideApplier>() is not { } applier)
        {
            progress?.Report(100);
            return;
        }

        // The history's entries older than a year go first: the pass may throw (a store it can't read).
        if (applier.History is { } history)
        {
            await history.PruneAsync(cancellationToken).ConfigureAwait(false);
        }

        await applier.RunPassAsync("Daily", prune: true, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = new TimeSpan(4, 15, 0).Ticks }];
}
