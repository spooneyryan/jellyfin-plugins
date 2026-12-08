using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// The flags a probe of the file found on its own audio tracks, by audio position.
/// </summary>
/// <param name="Commentary">The positions with the comment disposition.</param>
/// <param name="VisualImpaired">The positions with the visually-impaired disposition.</param>
internal sealed record FileFlags(IReadOnlyCollection<int> Commentary, IReadOnlyCollection<int> VisualImpaired)
{
    /// <summary>Gets no flags.</summary>
    public static FileFlags None { get; } = new([], []);
}
