using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.TagCloud.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TagCloud.Index;

/// <summary>
/// Builds the index once the server has started (the kit's startup gate), then again whenever a full rebuild is asked for:
/// a large batch of library changes, a removed folder, an admin's Recount, a source turned on. While it runs it also logs
/// the plugin's saved settings (<see cref="SettingsChanges"/>).
/// </summary>
/// <remarks>
/// A build that fails is logged here, once. While there is no index yet (the first build failed), the next try comes after
/// <see cref="FirstRetryDelay"/>, twice as long after each failure up to <see cref="MaxRetryDelay"/>, or at once when a
/// rebuild is asked for; once there is an index, a failed rebuild leaves it in use until the next ask (or the daily
/// maintenance).
/// </remarks>
internal sealed class TagCloudIndexWorker : KitBackgroundService
{
    /// <summary>The wait before a failed first build is tried again the first time.</summary>
    public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>The longest wait before a failed first build is tried again.</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(30);

    private readonly TagCloudIndex _index;

    /// <summary>
    /// Initializes a new instance of the <see cref="TagCloudIndexWorker"/> class.
    /// </summary>
    /// <param name="applicationHost">The server, for the startup gate.</param>
    /// <param name="index">The index.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock of the gate and the retries; the system clock by default.</param>
    public TagCloudIndexWorker(IServerApplicationHost applicationHost, TagCloudIndex index, ILogger logger, TimeProvider? time = null)
        : base(applicationHost, logger, time)
    {
        _index = index;
    }

    /// <summary>
    /// Builds the index, then again at every rebuild request, until <paramref name="stoppingToken"/> ends it.
    /// </summary>
    /// <param name="stoppingToken">Ends the loop.</param>
    /// <returns>A task that ends only by cancellation.</returns>
    internal async Task BuildLoopAsync(CancellationToken stoppingToken)
    {
        var reason = IndexBuildReason.Startup;
        var delay = FirstRetryDelay;
        while (true)
        {
            try
            {
                await _index.BuildAsync(reason, stoppingToken).ConfigureAwait(false);
                delay = FirstRetryDelay;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                var (phase, milliseconds) = _index.LastFailure ?? (TagCloudIndex.ReadingTitles, 0L);
                if (_index.Current is null)
                {
                    Logger.LogError(
                        ex,
                        "Building the Tag Cloud index failed while {Phase} after {Milliseconds} ms ({Reason}); there is no index yet, so it is tried again in {Seconds} s, or at once when a rebuild is asked for",
                        phase,
                        milliseconds,
                        reason,
                        delay.TotalSeconds);
                    reason = await WaitForRetryAsync(delay, stoppingToken).ConfigureAwait(false);
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
                    continue;
                }

                Logger.LogError(
                    ex,
                    "Building the Tag Cloud index failed while {Phase} after {Milliseconds} ms ({Reason}); the previous index stays in use until the next rebuild",
                    phase,
                    milliseconds,
                    reason);
            }

            reason = await _index.WaitForRebuildRequestAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        // The plugin instance exists once the startup gate is open. Its ConfigurationChanged runs inside the admin's save,
        // so nothing may throw out of it.
        var plugin = Plugin.Instance;
        EventHandler<BasePluginConfiguration>? onSaved = null;
        if (plugin is not null)
        {
            var changes = new SettingsChanges(plugin.Configuration, _index, Logger);
            onSaved = (_, saved) =>
            {
                try
                {
                    changes.Saved(saved as PluginConfiguration);
                }
#pragma warning disable CA1031 // Logging the settings must never fail the admin's save.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Logger.LogWarning(ex, "The saved Tag Cloud settings couldn't be compared with the previous ones");
                }
            };
            plugin.ConfigurationChanged += onSaved;
        }

        try
        {
            await BuildLoopAsync(stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            if (plugin is not null && onSaved is not null)
            {
                plugin.ConfigurationChanged -= onSaved;
            }
        }
    }

    // The wait after a failed first build: the delay, or a rebuild request if one comes first (its reason is the next
    // build's).
    private async Task<IndexBuildReason> WaitForRetryAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var request = _index.WaitForRebuildRequestAsync(waiting.Token);
        var timer = Task.Delay(delay, TimeProvider, waiting.Token);
        await Task.WhenAny(request, timer).ConfigureAwait(false);
        await waiting.CancelAsync().ConfigureAwait(false);
        stoppingToken.ThrowIfCancellationRequested();
        try
        {
            return await request.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return IndexBuildReason.Retry;
        }
    }
}
