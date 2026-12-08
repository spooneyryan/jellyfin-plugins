using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// "Track Names: Find unnamed commentary tracks": the local check over the whole library, weekly by default, daily, or
/// only when run by hand (the <c>CandidateScanSchedule</c> setting; <see cref="CandidateScanSchedule"/>). It reads
/// Jellyfin's stored streams and probes only the candidate files for their flags; it never writes to a media file.
/// </summary>
/// <remarks>Jellyfin creates it with its own service provider. Cancelling it stops the scan between files and probes,
/// and the earlier candidates stay.</remarks>
public sealed class FindCandidatesTask : IScheduledTask
{
    /// <summary>The task's key.</summary>
    public const string TaskKey = "TrackNamesFindCandidates";

    private readonly IServiceProvider _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="FindCandidatesTask"/> class.
    /// </summary>
    /// <param name="services">The server's service provider.</param>
    public FindCandidatesTask(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <inheritdoc />
    public string Name => "Track Names: Find unnamed commentary tracks";

    /// <inheritdoc />
    public string Key => TaskKey;

    /// <inheritdoc />
    public string Description => "Looks through the library for audio tracks that look like a commentary, an audio description or an isolated score with a name that says nothing, such as ENG - DOLBY. It reads what Jellyfin stored and never changes a file.";

    /// <inheritdoc />
    public string Category => "Track Names";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!KitAbiGuard.IsActive(_services) || _services.GetService<CandidateFinder>() is not { } finder)
        {
            progress?.Report(100);
            return;
        }

        await finder.RunAsync(progress, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => CandidateScanSchedule.DefaultTriggers(Plugin.Instance?.Configuration.CandidateScanSchedule);
}
