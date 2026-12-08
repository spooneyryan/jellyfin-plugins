using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// One reason: its stable code (<see cref="CandidateReasons"/>) and its text.
/// </summary>
/// <param name="Code">The code.</param>
/// <param name="Text">The text.</param>
internal sealed record CandidateReason(string Code, string Text);
