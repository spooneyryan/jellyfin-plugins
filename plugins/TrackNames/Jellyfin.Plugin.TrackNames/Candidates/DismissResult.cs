using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// What a dismissal of several items did (<see cref="CandidateStore.DismissAsync(IReadOnlyCollection{Guid}, Guid?, System.Threading.CancellationToken)"/>).
/// </summary>
/// <param name="Dismissals">Each found item's dismissal, and whether it was dismissed before.</param>
/// <param name="NotFound">The ids that are neither candidates nor dismissed.</param>
internal sealed record DismissResult(IReadOnlyList<(DismissalRecord Dismissal, bool AlreadyDismissed)> Dismissals, IReadOnlyList<Guid> NotFound);
