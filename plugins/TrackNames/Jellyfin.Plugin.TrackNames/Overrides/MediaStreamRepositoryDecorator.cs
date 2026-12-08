using System;
using System.Collections.Generic;
using System.Threading;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// Jellyfin's stream repository with the kept names put back inside every save: registered in its place
/// (<see cref="StreamRepositoryDecoration"/>), so when Jellyfin's probe saves a file's streams again, the file's own titles
/// of renamed tracks are never stored, not even for a moment, and that holds for locked items too. Reads pass through.
/// </summary>
/// <remarks>
/// Every save holds the item's lock (<see cref="OverrideApplier.EnterSave"/>, at most a few seconds), so the save is one
/// at a time with the plugin's own read-modify-writes of the item's rows. It never throws into Jellyfin's save:
/// <see cref="OverrideApplier.OnSaving"/> catches everything itself, and anything that still escapes is counted and the
/// streams go on unchanged; only Jellyfin's own save can fail it, as it would without the plugin. It takes the applier lazily, at the first save: the
/// applier needs the library, which Jellyfin builds with this repository among its parts.
/// </remarks>
internal sealed class MediaStreamRepositoryDecorator : IMediaStreamRepository
{
    private readonly IMediaStreamRepository _inner;
    private readonly DecoratorStatus _status;
    private readonly Func<OverrideApplier?> _applier;
    private readonly ILogger? _logger;
    private int _loggedFailure;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediaStreamRepositoryDecorator"/> class.
    /// </summary>
    /// <param name="inner">Jellyfin's own repository.</param>
    /// <param name="status">The decorator's status.</param>
    /// <param name="applier">Gets the applier, at the first save.</param>
    /// <param name="logger">Logs, once, a failure the applier didn't log itself (getting the applier).</param>
    public MediaStreamRepositoryDecorator(IMediaStreamRepository inner, DecoratorStatus status, Func<OverrideApplier?> applier, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(applier);
        _inner = inner;
        _status = status;
        _applier = applier;
        _logger = logger;
        status.Created();
    }

    /// <summary>Gets Jellyfin's own repository.</summary>
    internal IMediaStreamRepository Inner => _inner;

    /// <inheritdoc />
    public IReadOnlyList<MediaStream> GetMediaStreams(MediaStreamQuery filter) => _inner.GetMediaStreams(filter);

    /// <inheritdoc />
    public IReadOnlyList<string> GetMediaStreamLanguages(MediaStreamType mediaStreamType) => _inner.GetMediaStreamLanguages(mediaStreamType);

    /// <inheritdoc />
    public void SaveMediaStreams(Guid id, IReadOnlyList<MediaStream> streams, CancellationToken cancellationToken)
    {
        OverrideApplier? applier = null;
        IDisposable? held = null;
        try
        {
            applier = _applier();
            held = applier?.EnterSave(id);
        }
        catch (Exception ex)
        {
            // Getting the applier failed (EnterSave never throws); Jellyfin's save goes on without the names.
            _status.Failed();
            LogOnce(ex, "Track Names couldn't get its applier inside a save of an item's streams; the save went on without the kept track names");
        }

        try
        {
            if (applier is not null && streams is not null)
            {
                try
                {
                    applier.OnSaving(id, streams);
                }
                catch (Exception ex)
                {
                    // OnSaving logs its own failures and leaves the streams as they were; this one escaped it.
                    _status.Failed();
                    LogOnce(ex, "Track Names failed inside a save of an item's streams; the save went on as Jellyfin made it");
                }
            }

            // Jellyfin's own save, inside the item's lock, so no rename or re-apply reads the rows before it and writes
            // them back after it. Its own errors reach Jellyfin as they would without the plugin.
            _inner.SaveMediaStreams(id, streams!, cancellationToken);
        }
        finally
        {
            held?.Dispose();
        }
    }

    private void LogOnce(Exception ex, string message)
    {
        try
        {
            if (Interlocked.Exchange(ref _loggedFailure, 1) == 0)
            {
#pragma warning disable CA2254 // The two messages are constants.
                _logger?.LogWarning(ex, message);
#pragma warning restore CA2254
            }
        }
        catch (Exception)
        {
            // A logger that fails mustn't fail Jellyfin's save.
        }
    }
}
