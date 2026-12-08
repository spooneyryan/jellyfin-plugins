using System;
using System.Collections.Generic;
using System.Threading;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// An item's stream rows as the plugin reads and writes them: through Jellyfin's own repository, past the decorator, so
/// a reset can write the file's title back without the decorator putting the name in again.
/// </summary>
internal sealed class StreamRows
{
    /// <summary>
    /// Initializes a new instance of the <see cref="StreamRows"/> class.
    /// </summary>
    /// <param name="repository">Jellyfin's own repository (the decorator's inner one when it is in place).</param>
    public StreamRows(IMediaStreamRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        Repository = repository;
    }

    /// <summary>Gets Jellyfin's own repository.</summary>
    public IMediaStreamRepository Repository { get; }

    /// <summary>
    /// Reads all of an item's stream rows, every type, by stream index: a save replaces them all.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The rows.</returns>
    public IReadOnlyList<MediaStream> Read(Guid itemId) => Repository.GetMediaStreams(new MediaStreamQuery { ItemId = itemId }) ?? [];

    /// <summary>
    /// Writes all of an item's stream rows.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="rows">The rows.</param>
    /// <param name="cancellationToken">The cancellation.</param>
    public void Write(Guid itemId, IReadOnlyList<MediaStream> rows, CancellationToken cancellationToken)
        => Repository.SaveMediaStreams(itemId, rows, cancellationToken);
}
