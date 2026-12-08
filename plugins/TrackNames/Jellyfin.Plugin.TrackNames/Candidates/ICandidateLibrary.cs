using System;
using System.Collections.Generic;
using System.Threading;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// The videos the candidate scan reads: the ids first, then the items in chunks.
/// </summary>
internal interface ICandidateLibrary
{
    /// <summary>
    /// Gets the ids of every movie, episode and music video file in the library.
    /// </summary>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <returns>The ids.</returns>
    IReadOnlyList<Guid> VideoIds(CancellationToken cancellationToken);

    /// <summary>
    /// Gets the videos among some ids, leaving out what isn't a file of the library's own (extras, channel items, items
    /// without a path).
    /// </summary>
    /// <param name="ids">The ids, at most <see cref="CandidateLibrary.ChunkSize"/>.</param>
    /// <returns>The videos.</returns>
    IReadOnlyList<Video> Videos(IReadOnlyList<Guid> ids);
}
