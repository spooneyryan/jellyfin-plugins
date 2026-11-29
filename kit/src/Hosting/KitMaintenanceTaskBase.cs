using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Users;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Kit.Hosting;

/// <summary>
/// The base of a plugin's daily maintenance task, <c>&lt;Plugin&gt;: Maintenance</c>: it runs the
/// plugin's <see cref="KitMaintenance"/>, its steps in <see cref="KitMaintenanceOrder"/>. A plugin declares
/// <c>public sealed class &lt;Plugin&gt;MaintenanceTask(IServiceProvider services) : KitMaintenanceTaskBase(services, "&lt;Plugin&gt;",
/// &lt;time&gt;)</c>; the kit has no concrete task, since Jellyfin creates every public concrete one it finds.
/// </summary>
/// <remarks>
/// <para>Jellyfin creates scheduled tasks through <c>GetExports</c> with the service provider, so the task takes only the
/// <see cref="IServiceProvider"/> and resolves the maintenance when it runs. The default trigger is daily at the plugin's
/// staggered time (the five plugins with a maintenance are listed in <c>kit/README.md</c>, in its "Maintenance" item);
/// an admin can change it on the Scheduled Tasks page or start it there.</para>
/// <para>It returns at once when the ABI guard made the build inert or the plugin registered no
/// maintenance.</para>
/// </remarks>
public abstract class KitMaintenanceTaskBase : IScheduledTask
{
    private readonly IServiceProvider _services;
    private readonly string _pluginName;
    private readonly TimeSpan _dailyAt;

    /// <summary>
    /// Initializes a new instance of the <see cref="KitMaintenanceTaskBase"/> class.
    /// </summary>
    /// <param name="services">The server's service provider.</param>
    /// <param name="pluginName">The name shown on the Scheduled Tasks page, for the task's name, key and category; it may be
    /// shorter than <c>build.yaml</c>'s ("Bookmarks" for Bookmarks And Clips).</param>
    /// <param name="dailyAt">The time of day of the default trigger (the server's local time).</param>
    protected KitMaintenanceTaskBase(IServiceProvider services, string pluginName, TimeSpan dailyAt)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginName);
        if (dailyAt < TimeSpan.Zero || dailyAt >= TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(nameof(dailyAt), "The time of day must be within one day.");
        }

        _services = services;
        _pluginName = pluginName;
        _dailyAt = dailyAt;
    }

    /// <inheritdoc />
    public string Name => _pluginName + ": Maintenance";

    /// <inheritdoc />
    public string Key => _pluginName.Replace(" ", string.Empty, StringComparison.Ordinal) + "Maintenance";

    /// <summary>
    /// Gets the task's description on the Scheduled Tasks page. It names only the kit's upkeep the plugin registered: the
    /// records whose library item is gone with <c>AddKitDetachedRecords</c>, the users no longer on the server with
    /// <c>AddKitUsers</c> (read from the registrations, nothing is created).
    /// </summary>
    public string Description => Describe(_services);

    /// <inheritdoc />
    public string Category => _pluginName;

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!KitAbiGuard.IsActive(_services))
        {
            KitAbiGuard.LogTaskSkipped(_services, GetType(), KitMaintenance.LoggerComponent, "the plugin is inactive on this Jellyfin version");
            progress?.Report(100);
            return;
        }

        if (_services.GetService<KitMaintenance>() is not { } maintenance)
        {
            KitAbiGuard.LogTaskSkipped(_services, GetType(), KitMaintenance.LoggerComponent, "the plugin registered no maintenance");
            progress?.Report(100);
            return;
        }

        await maintenance.RunAsync(progress, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = _dailyAt.Ticks }];

    // The description from the plugin's registrations; with no way to ask (not Microsoft's container), the full text.
    internal static string Describe(IServiceProvider services)
    {
        var registered = services.GetService<IServiceProviderIsService>();
        var parts = new List<string> { "snapshots" };
        if (registered?.IsService(typeof(DetachedRecords)) ?? true)
        {
            parts.Add("records whose library item is gone (detached, archived, reattached)");
        }

        if (registered?.IsService(typeof(UserReconciler)) ?? true)
        {
            parts.Add("users no longer on the server");
        }

        return "Daily upkeep of the plugin's data: " + string.Join(", ", parts) + ".";
    }
}
