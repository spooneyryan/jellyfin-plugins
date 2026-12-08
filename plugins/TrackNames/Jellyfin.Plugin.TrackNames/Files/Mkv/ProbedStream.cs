using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// One stream as ffprobe reads it.
/// </summary>
internal sealed record ProbedStream
{
    /// <summary>Gets ffprobe's index.</summary>
    public int Index { get; init; }

    /// <summary>Gets the type: <c>video</c>, <c>audio</c>, <c>subtitle</c>, <c>attachment</c>, ...</summary>
    public string? CodecType { get; init; }

    /// <summary>Gets the codec's name.</summary>
    public string? CodecName { get; init; }

    /// <summary>Gets an audio stream's channels.</summary>
    public int? Channels { get; init; }

    /// <summary>Gets the stream's tags, as ffprobe names them (a TrackEntry's name is <c>title</c>; a track-level
    /// <c>TITLE</c> tag replaces it as <c>TITLE</c>).</summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    /// <summary>Gets a value indicating whether the stream is flagged a commentary.</summary>
    public bool Comment { get; init; }

    /// <summary>Gets a value indicating whether the stream is a cover picture (an attachment shown as a video stream).</summary>
    public bool AttachedPicture { get; init; }

    /// <summary>
    /// Gets the title Jellyfin reads from the stream: its <c>title</c> tag, in any case (Jellyfin reads tags ignoring
    /// case).
    /// </summary>
    [JsonIgnore]
    public string? Title => Tags.FirstOrDefault(t => string.Equals(t.Key, "title", StringComparison.OrdinalIgnoreCase)).Value;
}
