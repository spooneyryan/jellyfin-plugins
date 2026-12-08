using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// A candidate track with its score, the kind the evidence names (null when none, or more than one) and its reasons.
/// </summary>
/// <param name="Track">The track.</param>
/// <param name="Score">The score: 0 for a bare candidate, higher for more evidence.</param>
/// <param name="Kind">The kind (<see cref="TrackKinds"/>), or null.</param>
/// <param name="Reasons">The reasons, the one that makes it a candidate first.</param>
internal sealed record ScoredTrack(AudioTrack Track, int Score, string? Kind, IReadOnlyList<CandidateReason> Reasons);
