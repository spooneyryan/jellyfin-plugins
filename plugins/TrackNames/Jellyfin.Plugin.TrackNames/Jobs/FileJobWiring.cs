using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// After Jellyfin's startup: starts the file jobs' worker, which first puts right the jobs a stop interrupted (a write
/// checked and finished, or its file put back from its backup) and removes the jobs that ended long ago.
/// </summary>
internal sealed class FileJobWiring : KitBackgroundService
{
    private readonly FileJobRunner _runner;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileJobWiring"/> class.
    /// </summary>
    /// <param name="applicationHost">The server, for the startup gate.</param>
    /// <param name="runner">The runner.</param>
    /// <param name="logger">The logger.</param>
    public FileJobWiring(IServerApplicationHost applicationHost, FileJobRunner runner, ILogger<FileJobWiring> logger)
        : base(applicationHost, logger)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
    }

    /// <inheritdoc />
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        _runner.Start();
        await _runner.Recovered.WaitAsync(stoppingToken).ConfigureAwait(false);
        await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
    }
}
