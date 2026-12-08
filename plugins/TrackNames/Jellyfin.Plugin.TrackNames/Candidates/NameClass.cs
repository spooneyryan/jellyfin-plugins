using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// What a track's name is (<see cref="TrackNameWords.Classify"/>).
/// </summary>
internal enum NameClass
{
    /// <summary>No name, or only punctuation.</summary>
    Empty,

    /// <summary>Only generic words: language, codec, channels, brand.</summary>
    Generic,

    /// <summary>Generic words and the words of one kind ("Commentary", "Descriptive Audio"): what, but not who.</summary>
    KindOnly,

    /// <summary>A real name.</summary>
    Named
}
