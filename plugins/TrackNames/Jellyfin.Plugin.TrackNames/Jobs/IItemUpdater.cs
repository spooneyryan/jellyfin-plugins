using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// Shows a checked write in Jellyfin's own records, without a refresh: the stored streams' titles, and the item's file
/// time and size, so Jellyfin sees the file as the one it read.
/// </summary>
internal interface IItemUpdater
{
    /// <summary>
    /// Sets the titles of an item's stored audio streams and its file's time and size.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="titles">The titles, by audio position.</param>
    /// <param name="file">The file as it is after the write; null leaves the item's time and size.</param>
    /// <param name="cancellationToken">Stops waiting for the item's lock.</param>
    /// <returns>A task.</returns>
    Task ShowAsync(Video item, IReadOnlyDictionary<int, string?> titles, FileIdentity? file, CancellationToken cancellationToken);
}
