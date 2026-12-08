namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// One track of an MKV file, as <c>mkvmerge -J</c> tells it.
/// </summary>
internal sealed record MkvTrack
{
    /// <summary>Gets mkvmerge's id: the track's place in the file, from 0.</summary>
    public int Id { get; init; }

    /// <summary>Gets the type: <c>video</c>, <c>audio</c> or <c>subtitles</c>.</summary>
    public string Type { get; init; } = string.Empty;

    /// <summary>Gets mkvmerge's name of the codec ("AC-3").</summary>
    public string? Codec { get; init; }

    /// <summary>Gets the Matroska codec id ("A_AC3").</summary>
    public string? CodecId { get; init; }

    /// <summary>Gets the track's UID, in decimal: what <c>mkvpropedit --edit track:=&lt;uid&gt;</c> names.</summary>
    public string? Uid { get; init; }

    /// <summary>Gets the track's name (the TrackEntry's Name); null when it has none.</summary>
    public string? Name { get; init; }

    /// <summary>Gets an audio track's channels.</summary>
    public int? Channels { get; init; }

    /// <summary>Gets the language (ISO 639-2, "und" for none).</summary>
    public string? Language { get; init; }

    /// <summary>Gets the language as an IETF tag ("en").</summary>
    public string? LanguageIetf { get; init; }

    /// <summary>Gets the commentary flag: null when the file doesn't have the element at all, else its value.</summary>
    public bool? FlagCommentary { get; init; }

    /// <summary>Gets the track's <c>TITLE</c> tag, when it has one: players (and Jellyfin) show it instead of the name.</summary>
    public string? TagTitle { get; init; }
}
