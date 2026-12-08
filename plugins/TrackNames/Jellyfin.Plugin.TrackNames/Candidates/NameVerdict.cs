using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// A track name's class, and for <see cref="NameClass.KindOnly"/> the kind it names.
/// </summary>
/// <param name="Class">The class.</param>
/// <param name="Kind">The kind (<see cref="TrackKinds"/>), for a <see cref="NameClass.KindOnly"/> name.</param>
internal sealed record NameVerdict(NameClass Class, string? Kind = null)
{
    /// <summary>Gets the verdict for no name.</summary>
    public static NameVerdict Empty { get; } = new(NameClass.Empty);

    /// <summary>Gets the verdict for a generic name.</summary>
    public static NameVerdict Generic { get; } = new(NameClass.Generic);

    /// <summary>Gets the verdict for a real name.</summary>
    public static NameVerdict Named { get; } = new(NameClass.Named);

    /// <summary>Gets a value indicating whether the name names nothing more than the track's kind at most.</summary>
    public bool LooksUnnamed => Class != NameClass.Named;
}
