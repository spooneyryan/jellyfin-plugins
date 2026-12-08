using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// After Jellyfin's startup: loads the kept names, says once how they are put back (the decorator, or the fallback and
/// why), listens to the library (<c>ItemUpdated</c>, <c>ItemAdded</c>, <c>ItemRemoved</c>), and runs the startup check
/// of every record.
/// </summary>
internal sealed class OverrideWiring : KitBackgroundService
{
    private readonly ILibraryManager _library;
    private readonly OverrideApplier _applier;
    private readonly Func<object?> _streamRepository;

    /// <summary>
    /// Initializes a new instance of the <see cref="OverrideWiring"/> class.
    /// </summary>
    /// <param name="applicationHost">The server, for the startup gate.</param>
    /// <param name="library">Jellyfin's library.</param>
    /// <param name="applier">The applier.</param>
    /// <param name="streamRepository">Gets the stream repository Jellyfin uses (long made by then), so the decorator's
    /// status says whether it is the one in use.</param>
    /// <param name="logger">The logger.</param>
    public OverrideWiring(IServerApplicationHost applicationHost, ILibraryManager library, OverrideApplier applier, Func<object?> streamRepository, ILogger<OverrideWiring> logger)
        : base(applicationHost, logger)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(applier);
        ArgumentNullException.ThrowIfNull(streamRepository);
        _library = library;
        _applier = applier;
        _streamRepository = streamRepository;
    }

    /// <inheritdoc />
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        _applier.Store.TryGetCurrent(out _);
        try
        {
            _streamRepository();
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Track Names couldn't get Jellyfin's stream repository");
        }

        var decorator = _applier.Decorator;
        if (decorator.IsActive)
        {
            Logger.LogInformation("Track Names keeps its track names inside Jellyfin's own saves of a file's streams");
        }
        else
        {
            Logger.LogWarning(
                "Track Names can't keep its track names inside Jellyfin's own saves ({Reason}); it puts them back after each save instead, so a file's own names can show for a moment after Jellyfin reads the file again",
                decorator.Reason);
        }

        _library.ItemUpdated += OnItemUpdated;
        _library.ItemAdded += OnItemAdded;
        _library.ItemRemoved += OnItemRemoved;
        try
        {
            try
            {
                await _applier.RunPassAsync("Startup", prune: false, null, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The events still put names back; the daily task tries the whole check again.
                Logger.LogWarning(ex, "Track Names' startup check of its kept track names failed");
            }

            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            _library.ItemUpdated -= OnItemUpdated;
            _library.ItemAdded -= OnItemAdded;
            _library.ItemRemoved -= OnItemRemoved;
        }
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        if (e?.Item is { } item)
        {
            _applier.OnItemUpdated(item);
        }
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (e?.Item is { } item)
        {
            _applier.OnItemAdded(item);
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (e?.Item is { } item)
        {
            _applier.OnItemRemoved(item);
        }
    }
}
