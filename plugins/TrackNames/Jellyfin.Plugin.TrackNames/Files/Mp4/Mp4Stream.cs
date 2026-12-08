using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// One stream of an MP4 file as ffprobe reads it.
/// </summary>
internal sealed record Mp4Stream
{
    /// <summary>The default handler names ffmpeg and other muxers write, which Jellyfin doesn't show as a name.</summary>
    private const string SoundHandler = "SoundHandler";

    /// <summary>Gets ffprobe's index.</summary>
    public int Index { get; init; }

    /// <summary>Gets the type: <c>video</c>, <c>audio</c>, <c>subtitle</c>, <c>data</c>.</summary>
    public string? CodecType { get; init; }

    /// <summary>Gets the codec's name.</summary>
    public string? CodecName { get; init; }

    /// <summary>Gets the codec's tag (<c>mp4a</c>, <c>tmcd</c>, <c>text</c>, …).</summary>
    public string? CodecTag { get; init; }

    /// <summary>Gets the codec's profile.</summary>
    public string? Profile { get; init; }

    /// <summary>Gets an audio stream's channels.</summary>
    public int? Channels { get; init; }

    /// <summary>Gets an audio stream's channel layout.</summary>
    public string? ChannelLayout { get; init; }

    /// <summary>Gets an audio stream's sample rate, as ffprobe writes it.</summary>
    public string? SampleRate { get; init; }

    /// <summary>Gets a video stream's width.</summary>
    public int? Width { get; init; }

    /// <summary>Gets a video stream's height.</summary>
    public int? Height { get; init; }

    /// <summary>Gets a video stream's pixel format.</summary>
    public string? PixelFormat { get; init; }

    /// <summary>Gets a video stream's colour range, primaries, transfer and matrix, as ffprobe names them, in one text
    /// (<c>tv bt2020 smpte2084 bt2020nc</c>; a part ffprobe doesn't give is <c>-</c>).</summary>
    public string? Colour { get; init; }

    /// <summary>Gets a video stream's field order (<c>progressive</c>, <c>tt</c>, …).</summary>
    public string? FieldOrder { get; init; }

    /// <summary>Gets the frame count the header gives (an MP4 track's sample count).</summary>
    public long? Frames { get; init; }

    /// <summary>Gets when the stream starts, in seconds (its edit list's start).</summary>
    public double? StartTime { get; init; }

    /// <summary>Gets the stream's duration in seconds.</summary>
    public double? Duration { get; init; }

    /// <summary>Gets the stream's side data, as ffprobe writes it (<c>side_data_list</c>): each entry's type
    /// (<c>DOVI configuration record</c>, <c>Mastering display metadata</c>, <c>Content light level metadata</c>,
    /// <c>Display Matrix</c>, …) and its other fields as one canonical text, in ffprobe's order.</summary>
    public IReadOnlyList<string> SideData { get; init; } = [];

    /// <summary>Gets the stream's tags.</summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    /// <summary>Gets the stream's dispositions (<c>default</c>, <c>comment</c>, <c>attached_pic</c>, …).</summary>
    public IReadOnlyDictionary<string, int> Disposition { get; init; } = new Dictionary<string, int>();

    /// <summary>Gets a value indicating whether the stream is a cover picture.</summary>
    [JsonIgnore]
    public bool AttachedPicture => Flag("attached_pic");

    /// <summary>Gets a value indicating whether the stream is flagged a commentary (an MP4 <c>kind</c> box).</summary>
    [JsonIgnore]
    public bool Comment => Flag("comment");

    /// <summary>Gets what the stream is for the check: <c>picture</c> for a cover, else its type.</summary>
    [JsonIgnore]
    public string Kind => AttachedPicture ? "picture" : CodecType ?? "unknown";

    /// <summary>
    /// Gets the track's name in the file, as ffmpeg writes it back: its <c>title</c> tag, else its <c>name</c> (ffprobe
    /// reads an MP4 track's <c>udta/name</c> box as <c>name</c>; ffmpeg writes it from <c>title</c>).
    /// </summary>
    [JsonIgnore]
    public string? FileName => Tag("title") ?? Tag("name");

    /// <summary>
    /// Gets the name Jellyfin 12.4 reads for an audio track (<c>ProbeResultNormalizer</c>): <c>title</c>, else
    /// <c>name</c>, else <c>handler_name</c> unless it is the default <c>SoundHandler</c>.
    /// </summary>
    [JsonIgnore]
    public string? ShownName
    {
        get
        {
            if (FileName is { } name)
            {
                return name;
            }

            var handler = Tag("handler_name");
            return string.IsNullOrEmpty(handler) || string.Equals(handler, SoundHandler, StringComparison.OrdinalIgnoreCase) ? null : handler;
        }
    }

    /// <summary>Gets the stream's language tag.</summary>
    [JsonIgnore]
    public string? Language => Tag("language");

    /// <summary>
    /// Gets a tag by its name, in any case (Jellyfin reads tags ignoring case); an empty one is none.
    /// </summary>
    /// <param name="name">The tag.</param>
    /// <returns>Its value, or null.</returns>
    public string? Tag(string name)
    {
        foreach (var (key, value) in Tags)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// Gets a disposition.
    /// </summary>
    /// <param name="name">The disposition.</param>
    /// <returns>Whether it is set.</returns>
    public bool Flag(string name) => Disposition.TryGetValue(name, out var value) && value != 0;
}
