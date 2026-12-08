using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// An MP4 file as Jellyfin's ffprobe reads it from its headers (<c>-show_streams -show_chapters -show_format</c>, no
/// packet read), or with every packet counted (<c>-count_packets</c>): what the check before the swap compares, and what
/// the copy's arguments are built from. Kept in the job, so a restart checks the swapped file against it.
/// </summary>
internal sealed record Mp4Probe
{
    /// <summary>Gets the streams, in ffprobe's order.</summary>
    public IReadOnlyList<Mp4Stream> Streams { get; init; } = [];

    /// <summary>Gets the container ffprobe reads the file as (<c>format_name</c>: <c>mov,mp4,m4a,3gp,3g2,mj2</c> for an
    /// MP4, <c>mpegts</c> for an MPEG transport stream whatever its name), or null when it doesn't say.</summary>
    public string? FormatName { get; init; }

    /// <summary>Gets the file's duration in seconds, as ffprobe reads it.</summary>
    public double? Duration { get; init; }

    /// <summary>Gets the file's size in bytes, as ffprobe reads it.</summary>
    public long? Size { get; init; }

    /// <summary>Gets the global tags (<c>title</c>, <c>comment</c>, <c>major_brand</c>, …).</summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    /// <summary>Gets the chapters.</summary>
    public IReadOnlyList<Mp4Chapter> Chapters { get; init; } = [];

    /// <summary>Gets the audio streams, in the file's order (the n-th is the track at audio position n).</summary>
    [JsonIgnore]
    public IReadOnlyList<Mp4Stream> Audio => Streams.Where(s => s.CodecType == "audio").ToList();

    /// <summary>Gets the streams the copy keeps: every stream but the data streams (the chapter text track is written
    /// again from the chapters).</summary>
    [JsonIgnore]
    public IReadOnlyList<Mp4Stream> Kept => Streams.Where(s => s.CodecType != "data").ToList();

    /// <summary>
    /// Gets ffprobe's arguments.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Arguments(string path)
        => ["-hide_banner", "-v", "error", "-show_streams", "-show_chapters", "-show_format", "-of", "json", path];

    /// <summary>
    /// Reads ffprobe's JSON.
    /// </summary>
    /// <param name="json">The output.</param>
    /// <returns>The file; null when the output isn't ffprobe's.</returns>
    public static Mp4Probe? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var list = new List<Mp4Stream>();
            foreach (var s in streams.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object))
            {
                var disposition = new Dictionary<string, int>(StringComparer.Ordinal);
                if (s.TryGetProperty("disposition", out var d) && d.ValueKind == JsonValueKind.Object)
                {
                    foreach (var flag in d.EnumerateObject())
                    {
                        if (flag.Value.TryGetInt32(out var value))
                        {
                            disposition[flag.Name] = value;
                        }
                    }
                }

                list.Add(new Mp4Stream
                {
                    Index = Int(s, "index") ?? -1,
                    CodecType = Text(s, "codec_type"),
                    CodecName = Text(s, "codec_name"),
                    CodecTag = Text(s, "codec_tag_string"),
                    Profile = Text(s, "profile"),
                    Channels = Int(s, "channels"),
                    ChannelLayout = Text(s, "channel_layout"),
                    SampleRate = Text(s, "sample_rate"),
                    Width = Int(s, "width"),
                    Height = Int(s, "height"),
                    PixelFormat = Text(s, "pix_fmt"),
                    Colour = Text(s, "codec_type") == "video" ? string.Join(' ', new[] { "color_range", "color_primaries", "color_transfer", "color_space" }.Select(f => Text(s, f) ?? "-")) : null,
                    FieldOrder = Text(s, "field_order"),
                    Frames = Long(s, "nb_frames"),
                    StartTime = Double(s, "start_time"),
                    Duration = Double(s, "duration"),
                    Tags = TagsOf(s),
                    SideData = SideDataOf(s),
                    Disposition = disposition
                });
            }

            var chapters = new List<Mp4Chapter>();
            if (root.TryGetProperty("chapters", out var c) && c.ValueKind == JsonValueKind.Array)
            {
                foreach (var chapter in c.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object))
                {
                    var tags = TagsOf(chapter);
                    chapters.Add(new Mp4Chapter(Double(chapter, "start_time") ?? 0, tags.TryGetValue("title", out var title) ? title : null));
                }
            }

            var format = root.TryGetProperty("format", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
            return new Mp4Probe
            {
                Streams = list,
                Chapters = chapters,
                FormatName = format.ValueKind == JsonValueKind.Object && format.TryGetProperty("format_name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null,
                Duration = format.ValueKind == JsonValueKind.Object ? Double(format, "duration") : null,
                Size = format.ValueKind == JsonValueKind.Object ? Long(format, "size") : null,
                Tags = format.ValueKind == JsonValueKind.Object ? TagsOf(format) : new Dictionary<string, string>()
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Each side data entry as "<type>: <field>=<value>; …" (its fields in ffprobe's order, numbers as written).
    private static List<string> SideDataOf(JsonElement stream)
    {
        var list = new List<string>();
        if (!stream.TryGetProperty("side_data_list", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var entry in entries.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
        {
            var type = Text(entry, "side_data_type") ?? "unknown";
            var fields = entry.EnumerateObject()
                .Where(p => p.Name != "side_data_type")
                .Select(p => p.Name + "=" + (p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText()));
            list.Add(type + ": " + string.Join("; ", fields));
        }

        return list;
    }

    private static Dictionary<string, string> TagsOf(JsonElement element)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object)
        {
            foreach (var tag in t.EnumerateObject().Where(x => x.Value.ValueKind == JsonValueKind.String))
            {
                tags[tag.Name] = tag.Value.GetString() ?? string.Empty;
            }
        }

        return tags;
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        } : null;

    private static int? Int(JsonElement element, string name)
        => Long(element, name) is { } value && value is >= int.MinValue and <= int.MaxValue ? (int)value : null;

    private static long? Long(JsonElement element, string name)
        => Text(element, name) is { } text && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static double? Double(JsonElement element, string name)
        => Text(element, name) is { } text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
}
